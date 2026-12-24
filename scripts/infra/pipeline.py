#!/usr/bin/env python3
"""Plan and apply Dev infrastructure, then release application images.

  pipeline.py services                       check services.json and list the images to build
  pipeline.py plan messaging|rabbitmq        show infrastructure changes and their digest
  pipeline.py apply messaging|rabbitmq SHA   apply exactly the infrastructure changes with that digest
  pipeline.py release images.json            migrate the database and switch the apps to new images

Used by .github/workflows/deploy-dev.yml. Azure sign-in, TF_VAR_subscription_id and TF_VAR_tenant_id come from
the caller. The logs are public, so they name resources and settings but never show values.
"""
import argparse
import copy
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request

ROOT = Path(__file__).resolve().parents[2]
ENVIRONMENT = ROOT / '.tofu/envs/dev'
SERVICES = ENVIRONMENT / 'messaging/services.json'
GROUP = 'Sankrav-dev-Messaging'
MIGRATE_JOB = 'caj-messaging-migrate-dev'
MIGRATE_ADDRESS = 'azurerm_container_app_job.migrate'
READY_URL = 'https://messages.sankrav.com/health/ready'
PLACEHOLDER = 'mcr.microsoft.com/k8se/quickstart'
IMAGE = r'ghcr\.io/chanakya-net/sankrav\.messages/{}@sha256:[0-9a-f]{{64}}'

CORE = {'admin', 'migrate', 'webhooks', 'worker'}
RESERVED = {'plan', 'deploy', 'infra', 'migrator', 'router', 'agent-check'}
APP_SETTINGS = {
    'port', 'external', 'health_path', 'cpu', 'memory', 'min_replicas', 'max_replicas', 'env', 'secrets', 'database_role'}

# What each pipeline identity may change. Everything else, such as vault settings, stays with the bootstrap operator.
CREATE, UPDATE, DELETE = 'create', 'update', 'delete'
ALLOWED = {
    'messaging': {
        'azurerm_container_app': {CREATE, UPDATE, DELETE},
        'azurerm_container_app_job': {CREATE, UPDATE, DELETE},
        'azurerm_container_app_environment': {UPDATE},
        'azurerm_user_assigned_identity': {CREATE, UPDATE, DELETE},
        'azurerm_role_assignment': {CREATE, DELETE},
        'azurerm_storage_share': {CREATE, UPDATE},
        'terraform_data': {CREATE, UPDATE, DELETE},
        'Microsoft.App/containerApps': {CREATE, UPDATE, DELETE},
        'Microsoft.App/managedEnvironments/storages': {CREATE, UPDATE},
    },
    'rabbitmq': {
        'azurerm_virtual_network': {CREATE, UPDATE},
        'azurerm_subnet': {CREATE, UPDATE},
        'azurerm_network_security_group': {CREATE, UPDATE},
        'azurerm_network_interface': {CREATE, UPDATE},
        'azurerm_network_interface_security_group_association': {CREATE, UPDATE},
        'azurerm_public_ip': {CREATE, UPDATE},
        'azurerm_linux_virtual_machine': {CREATE, UPDATE},
    },
}
GRANTABLE_ROLES = {'Key Vault Secrets User', 'Key Vault Crypto Service Encryption User'}
# Azure fills these in, or the provider never stores them.
COMPUTED = {
    'output', 'latest_revision_name', 'latest_revision_fqdn', 'outbound_ip_addresses',
    'sensitive_body', 'ignore_body_changes'}
POLL_SECONDS = 10


class PipelineError(Exception):
    """A problem to show as one plain sentence."""


# Service list

def read_services(path=SERVICES, root=ROOT):
    services = json.loads(path.read_text())
    if CORE - set(services):
        raise PipelineError(f'services.json must keep {", ".join(sorted(CORE))}.')
    for name, service in services.items():
        check_service(name, service, root)
    listed = {service['dockerfile'] for service in services.values()}
    found = {str(file.relative_to(root)) for file in root.glob('src/backend/src/*/Dockerfile*')}
    if found - listed:
        raise PipelineError(f'Add {", ".join(sorted(found - listed))} to {path.name} so that it is deployed.')
    return services


def check_service(name, service, root):
    if not re.fullmatch(r'[a-z][a-z0-9-]{0,13}[a-z0-9]', name) or '--' in name or name in RESERVED:
        raise PipelineError(f'"{name}" is not a usable service name. Use 2 to 15 lowercase letters, digits or single dashes.')
    if set(service) - {'dockerfile', 'app'} or not (root / service.get('dockerfile', '-')).is_file():
        raise PipelineError(f'{name} needs an existing "dockerfile", and optionally an "app" block.')
    if name in CORE:
        if 'app' in service:
            raise PipelineError(f'{name} is configured in its own .tf file, not in services.json.')
        return
    if 'app' not in service:
        raise PipelineError(f'{name} needs an "app" block, or it would be built but never deployed.')
    app = service['app']
    if set(app) - APP_SETTINGS:
        raise PipelineError(f'{name} has unknown settings: {", ".join(sorted(set(app) - APP_SETTINGS))}.')
    if 'port' not in app and {'external', 'health_path'} & set(app):
        raise PipelineError(f'{name} needs a "port" for its external address or health check.')
    if set(app.get('env', {})) & set(app.get('secrets', {})):
        raise PipelineError(f'{name} sets the same variable in "env" and "secrets".')
    if any(not re.fullmatch(r'[a-z0-9]([a-z0-9-]*[a-z0-9])?', secret) for secret in app.get('secrets', {}).values()):
        raise PipelineError(f'{name} needs vault secret names in lowercase letters, digits and dashes.')


# OpenTofu

def tofu(target, *arguments, variables=None, stream=False, accept=(0,)):
    process = subprocess.run(
        ['tofu', f'-chdir={ENVIRONMENT / target}', *arguments], capture_output=True, text=True, check=False,
        env={**os.environ, 'TF_IN_AUTOMATION': 'true', 'TF_INPUT': 'false', **(variables or {})})
    if stream:
        report_events(process.stdout)
    if process.returncode not in accept:
        if process.stderr.strip():
            print(redact(process.stderr), file=sys.stderr)
        raise PipelineError(f'"tofu {arguments[0]}" failed for {target}.')
    return process.stdout


def report_events(output):
    for line in output.splitlines():
        try:
            event = json.loads(line)
        except ValueError:
            continue
        if event.get('type') in ('apply_complete', 'apply_errored'):
            hook = event['hook']
            if hook['action'] == 'read':
                continue
            result = 'done' if event['type'] == 'apply_complete' else 'FAILED'
            print(f'{hook["action"]} {hook["resource"]["addr"]}: {result}', flush=True)
        elif event.get('type') == 'diagnostic' and event['diagnostic'].get('severity') == 'error':
            problem = event['diagnostic']
            print(f'::error::{redact(problem["summary"])} ({problem.get("address", "no resource")})', flush=True)


def redact(text):
    text = re.sub(r'[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}', '<id>', text)
    return ' '.join(re.sub(r'\b\d{1,3}(\.\d{1,3}){3}\b', '<ip>', text).split())


def read_state(target):
    tofu(target, 'init', '-lockfile=readonly')
    state = json.loads(tofu(target, 'show', '-json')).get('values')
    if not state:
        raise PipelineError(f'{target} has no recorded state. Stop and check the backend before changing anything.')
    return state


def objects(value):
    if isinstance(value, dict):
        yield value
        value = value.values()
    elif not isinstance(value, list):
        return
    for item in value:
        yield from objects(item)


def running_images(values, services):
    """Images of released services. Containers are named after their service."""
    return {
        item['name']: item['image'] for item in objects(values)
        if item.get('name') in services and isinstance(item.get('image'), str) and not item['image'].startswith(PLACEHOLDER)}


def variables(target, state, services):
    if target == 'messaging':
        return image_variable(running_images(state, services))
    # The broker keeps its current SSH key and address list. rabbitmq/plan.sh changes them deliberately.
    resources = {item['address']: item['values'] for item in state['root_module']['resources']}
    rules = resources['azurerm_network_security_group.broker']['security_rule']
    addresses = next(rule['source_address_prefixes'] for rule in rules if rule['name'] == 'publisher-amqps')
    key = resources['azurerm_linux_virtual_machine.broker']['admin_ssh_key'][0]['public_key']
    return {'TF_VAR_publisher_ips': json.dumps(sorted(addresses)), 'TF_VAR_admin_public_key': key}


def image_variable(images):
    return {'TF_VAR_images': json.dumps(images, sort_keys=True)}


def make_plan(target, file, values, *options, lock=True):
    # The plan identity can only read, so it cannot refresh secrets or take the lock. Only this pipeline changes
    # these resources, which keeps the recorded state current.
    locking = ['-lock-timeout=5m'] if lock else ['-lock=false']
    tofu(target, 'plan', '-json', '-refresh=false', *locking, f'-out={file}', *options, variables=values, stream=True)
    return json.loads(tofu(target, 'show', '-json', str(file)))


def apply_plan(target, file):
    tofu(target, 'apply', '-json', '-lock-timeout=5m', str(file), stream=True)


# Reading a plan

def changes(plan):
    return [item for item in plan.get('resource_changes', []) if is_change(item)]


def is_change(item):
    actions = item['change']['actions']
    if actions in (['no-op'], ['read']):
        return False
    return actions != [UPDATE] or bool(changed_settings(item))


def kind(item):
    if item['type'] != 'azapi_resource':
        return item['type']
    return (item['change']['after'] or item['change']['before'])['type'].split('@')[0]


def changed_settings(item, clean=lambda value: value):
    change = item['change']
    after = with_unknown(change['after'], change.get('after_unknown'))
    before, after = (clean(without_domains(values)) for values in (change['before'], after))
    paths = []
    for key in sorted((set(before) | set(after)) - COMPUTED):
        compare(before.get(key), after.get(key), key, paths)
    return paths


def with_unknown(value, unknown):
    """Mark settings that Azure decides during the change, so that they never look unchanged."""
    if unknown is True:
        return '<known after apply>'
    if isinstance(unknown, dict):
        value = value or {}
        return {**value, **{key: with_unknown(value.get(key), item) for key, item in unknown.items() if key in value or item}}
    if isinstance(unknown, list) and isinstance(value, list) and len(unknown) == len(value):
        return [with_unknown(*pair) for pair in zip(value, unknown)]
    return value


def compare(before, after, path, paths):
    if isinstance(before, dict) and isinstance(after, dict):
        for key in sorted(set(before) | set(after)):
            compare(before.get(key), after.get(key), f'{path}.{key}', paths)
    elif isinstance(before, list) and isinstance(after, list) and len(before) == len(after):
        for index, pair in enumerate(zip(before, after)):
            compare(*pair, f'{path}[{index}]', paths)
    elif before != after and [before, after] not in ([None, ''], ['', None]):
        paths.append(path)


def without_domains(values):
    """Custom domains are managed by hand, so a different binding is not a change to approve."""
    values = copy.deepcopy(values)
    for item in objects(values):
        item.pop('customDomains', None)
    return values


def without_images(services):
    def clean(values):
        for item in objects(values):
            if item.get('name') in services and 'image' in item:
                item['image'] = None
        return values
    return clean


def digest(items):
    reviewed = [
        {'address': item['address'], **{key: item['change'].get(key) for key in ('actions', 'before', 'after', 'after_unknown')}}
        for item in items]
    return hashlib.sha256(json.dumps(reviewed, sort_keys=True).encode()).hexdigest()


# Infrastructure

def plan_infrastructure(target, file, lock=True):
    services = read_services()
    state = read_state(target)
    plan = make_plan(target, file, variables(target, state, services), lock=lock)
    items = changes(plan)
    check_infrastructure(target, items)
    if target == 'messaging':
        before, after = running_images(state, services), running_images(plan['planned_values'], services)
        if any(after.get(name) != image for name, image in before.items()):
            raise PipelineError('This infrastructure change would replace a running image. Only a release may do that.')
    return items


def check_infrastructure(target, items):
    blocked = [item['address'] for item in items if not permitted(target, item)]
    if blocked:
        raise PipelineError(
            f'The pipeline may not make this change: {", ".join(blocked)}. The bootstrap operator applies it by hand.')


def permitted(target, item):
    change = item['change']
    if set(change['actions']) - ALLOWED[target].get(kind(item), set()):
        return False
    if item['type'] != 'azurerm_role_assignment':
        return True
    return all(side.get('role_definition_name') in GRANTABLE_ROLES for side in (change['before'], change['after']) if side)


def plan_command(target):
    with tempfile.TemporaryDirectory() as folder:
        items = plan_infrastructure(target, Path(folder) / 'plan', lock=False)
    counts = count(items)
    summary = [f'### Infrastructure change: {target}', '', counts]
    if any(DELETE in item['change']['actions'] for item in items):
        summary += ['', '> [!WARNING]', '> This deletes or replaces resources.']
    if items:
        summary += ['', '| Action | Resource | Settings |', '| --- | --- | --- |']
        summary += [describe(item) for item in items]
    summary += [line for item in items for line in app_settings(item)]
    summarize(summary)
    output(changed=str(bool(items)).lower(), digest=digest(items), counts=counts)


def count(items):
    if not items:
        return 'no changes'
    actions = ['replace' if len(item['change']['actions']) > 1 else item['change']['actions'][0] for item in items]
    return ', '.join(f'{actions.count(name)} to {name}' for name in (CREATE, UPDATE, 'replace', DELETE) if name in actions)


def describe(item):
    settings = changed_settings(item) if item['change']['actions'] == [UPDATE] else []
    shown = ', '.join(f'`{path}`' for path in settings[:8]) + (f' and {len(settings) - 8} more' if len(settings) > 8 else '')
    return f'| {" + ".join(item["change"]["actions"])} | `{item["address"]}` | {shown} |'


def app_settings(item):
    """The settings of a new or edited app. services.json is public, so its values may be shown."""
    after = item['change']['after']
    if not item['address'].startswith('terraform_data.service[') or not after:
        return []
    name = item['address'].split('"')[1]
    settings = json.dumps(read_services()[name].get('app', {}), indent=2)
    return ['', f'Settings of `{name}` in services.json:', '', '```json', settings, '```']


def apply_command(target, reviewed):
    with tempfile.TemporaryDirectory() as folder:
        file = Path(folder) / 'plan'
        if digest(plan_infrastructure(target, file)) != reviewed:
            raise PipelineError('The changes are no longer the ones you reviewed. Start the workflow again for a new review.')
        apply_plan(target, file)


# Release

def release_command(path):
    services = read_services()
    images = json.loads(path.read_text())
    if set(images) != set(services):
        raise PipelineError('The release needs exactly one image for every service.')
    for name, image in images.items():
        if not re.fullmatch(IMAGE.format(re.escape(name)), image):
            raise PipelineError(f'The {name} image is not one of ours pinned by digest.')
    state = read_state('messaging')
    new = set(services) - set(running_images(state, services))
    # Check the whole release before the migration touches the database.
    with tempfile.TemporaryDirectory() as folder:
        plan = make_plan('messaging', Path(folder) / 'plan', image_variable(images))
        check_release(changes(plan), services, new)
    print('Updating the migration job.', flush=True)
    apply_release(images, services, new, f'-target={MIGRATE_ADDRESS}')
    migrate()
    print('Switching the apps to the new images.', flush=True)
    apply_release(images, services, new)
    verify(images)


def apply_release(images, services, new, *options):
    with tempfile.TemporaryDirectory() as folder:
        file = Path(folder) / 'plan'
        plan = make_plan('messaging', file, image_variable(images), *options)
        check_release(changes(plan), services, new)
        apply_plan('messaging', file)


def check_release(items, services, new):
    """A release changes images. A new app also receives the settings that its placeholder left out."""
    first = {f'azurerm_container_app.service["{name}"]' for name in new}
    for item in items:
        settings = ['the resource itself']
        if item['change']['actions'] == [UPDATE]:
            settings = changed_settings(item, without_images(services))
            if item['address'] in first:
                settings = [path for path in settings if re.split(r'[.\[]', path)[0] not in ('template', 'secret')]
        if settings:
            raise PipelineError(
                f'{item["address"]} needs an infrastructure change first ({", ".join(settings[:5])}).')


def migrate():
    execution = az('containerapp', 'job', 'start', '-g', GROUP, '-n', MIGRATE_JOB, '--query', 'name')

    def finished():
        status = az(
            'containerapp', 'job', 'execution', 'show', '-g', GROUP, '-n', MIGRATE_JOB,
            '--job-execution-name', execution, '--query', 'properties.status')
        if status in ('Failed', 'Stopped', 'Degraded'):
            raise PipelineError(f'The database migration ended as "{status}". The apps still run their previous images.')
        return status == 'Succeeded'

    wait_for(finished, 12, 'The database migration did not finish in time. The apps still run their previous images.')
    print('The database migration succeeded.', flush=True)


def verify(images):
    waiting = set(images.values()) - {images['migrate']}
    apps = az('containerapp', 'list', '-g', GROUP, '--query', '[].{name:name,images:properties.template.containers[].image}')
    for app in (item['name'] for item in apps if waiting & set(item['images'])):
        wait_for(
            lambda app=app: healthy(app, images), 10,
            f'{app} did not become healthy. Azure keeps its previous version running if that still works.')
        waiting -= set(revision_images(app, latest(app)['latest']))
        print(f'{app} is healthy on the new images.', flush=True)
    if waiting:
        raise PipelineError('Some new images are not running.')
    wait_for(lambda: answers(READY_URL), 3, 'The dashboard address does not answer.')
    print('The dashboard answers.', flush=True)


def healthy(app, images):
    now = latest(app)
    if not now['latest'] or now['latest'] != now['ready']:
        return False
    # Right after an update Azure can still name the old revision, which is healthy but runs the old images.
    ours = [image for image in revision_images(app, now['latest']) if '/sankrav' in image]
    return bool(ours) and set(ours) <= set(images.values())


def latest(app):
    return az(
        'containerapp', 'show', '-g', GROUP, '-n', app, '--query',
        'properties.{latest:latestRevisionName,ready:latestReadyRevisionName}')


def revision_images(app, revision):
    return az(
        'containerapp', 'revision', 'show', '-g', GROUP, '-n', app, '--revision', revision,
        '--query', 'properties.template.containers[].image')


def answers(url):
    try:
        with urllib.request.urlopen(url, timeout=15) as response:
            return response.status == 200
    except (urllib.error.URLError, TimeoutError):
        return False


def wait_for(condition, minutes, problem):
    deadline = time.monotonic() + minutes * 60
    while not condition():
        if time.monotonic() >= deadline:
            raise PipelineError(problem)
        time.sleep(POLL_SECONDS)


def az(*arguments):
    result = subprocess.run(
        ['az', *arguments, '--only-show-errors', '--output', 'json'], capture_output=True, text=True, check=False)
    if result.returncode != 0:
        code = re.search(r'\((\w+)\)', result.stderr)
        raise PipelineError(f'"az {" ".join(arguments[:3])}" failed ({code[1] if code else "no error code"}).')
    return json.loads(result.stdout or 'null')


# GitHub

def summarize(lines):
    text = '\n'.join(lines) + '\n'
    print(text)
    if os.environ.get('GITHUB_STEP_SUMMARY'):
        with open(os.environ['GITHUB_STEP_SUMMARY'], 'a', encoding='utf-8') as file:
            file.write(text)


def output(**values):
    if os.environ.get('GITHUB_OUTPUT'):
        with open(os.environ['GITHUB_OUTPUT'], 'a', encoding='utf-8') as file:
            file.writelines(f'{key}={value}\n' for key, value in values.items())


def services_command():
    services = read_services()
    matrix = [{'name': name, 'dockerfile': service['dockerfile']} for name, service in sorted(services.items())]
    print(f'{len(matrix)} services: {", ".join(sorted(services))}')
    output(services=json.dumps(matrix))


def main(arguments=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest='command', required=True)
    commands.add_parser('services')
    commands.add_parser('plan').add_argument('target', choices=ALLOWED)
    apply = commands.add_parser('apply')
    apply.add_argument('target', choices=ALLOWED)
    apply.add_argument('digest')
    commands.add_parser('release').add_argument('images', type=Path)
    options = parser.parse_args(arguments)
    try:
        if options.command == 'services':
            services_command()
        elif options.command == 'plan':
            plan_command(options.target)
        elif options.command == 'apply':
            apply_command(options.target, options.digest)
        else:
            release_command(options.images)
    except PipelineError as problem:
        print(f'::error::{problem}')
        return 1
    return 0


if __name__ == '__main__':
    sys.exit(main())
