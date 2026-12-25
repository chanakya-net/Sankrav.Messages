"""Checks services.json, which lists every image of Messages, and hands the list to the build."""

import json
import os
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
SERVICES = Path(__file__).with_name('services.json')
# deploy/k3s and the migration of the cluster need these.
CORE = {'admin', 'migrate', 'webhooks', 'worker'}


class ServicesError(Exception):
    """A problem to show as one plain sentence."""


def read_services(path=SERVICES, root=ROOT):
    services = json.loads(path.read_text())
    if CORE - set(services):
        raise ServicesError(f'services.json must keep {", ".join(sorted(CORE))}.')
    for name, service in services.items():
        check_service(name, service, root)
    listed = {service['dockerfile'] for service in services.values()}
    found = {str(file.relative_to(root)) for file in root.glob('src/backend/src/*/Dockerfile*')}
    if found - listed:
        raise ServicesError(f'Add {", ".join(sorted(found - listed))} to {path.name} so that it is built.')
    return services


def check_service(name, service, root):
    # build.yml builds the agent of RabbitMQ under this name.
    if not re.fullmatch(r'[a-z][a-z0-9-]{0,13}[a-z0-9]', name) or '--' in name or name == 'agent':
        raise ServicesError(f'"{name}" is not a usable service name. Use 2 to 15 lowercase letters, digits or single dashes.')
    if set(service) != {'dockerfile'} or not (root / service['dockerfile']).is_file():
        raise ServicesError(f'{name} needs an existing "dockerfile" and nothing else.')


def main():
    try:
        services = read_services()
    except ServicesError as problem:
        print(f'::error::{problem}')
        return 1
    matrix = [{'name': name, 'dockerfile': service['dockerfile']} for name, service in sorted(services.items())]
    print(f'{len(matrix)} services: {", ".join(sorted(services))}')
    if os.environ.get('GITHUB_OUTPUT'):
        with open(os.environ['GITHUB_OUTPUT'], 'a', encoding='utf-8') as file:
            file.write(f'services={json.dumps(matrix)}\n')
    return 0


if __name__ == '__main__':
    sys.exit(main())
