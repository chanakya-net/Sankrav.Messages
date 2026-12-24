"""Check the rules that separate infrastructure changes from releases."""

import copy
import json
import tempfile
import unittest
from pathlib import Path
from unittest import mock

import pipeline
from pipeline import PipelineError

SERVICES = {name: {} for name in ('admin', 'migrate', 'webhooks', 'worker', 'reports')}
OLD, NEW = 'ghcr.io/chanakya-net/old', 'ghcr.io/chanakya-net/new'


def worker(image=OLD, **values):
    return {'name': 'ca-messaging-worker-dev', 'template': [{'min_replicas': 1, 'container': [{'name': 'worker', 'image': image}]}], **values}


def admin(image=OLD, domains=(), port=8080):
    return {'type': 'Microsoft.App/containerApps@2025-01-01', 'body': {'properties': {
        'configuration': {'ingress': {'targetPort': port, 'customDomains': list(domains)}},
        'template': {'containers': [{'name': 'admin', 'image': image}, {'name': 'router', 'image': 'nginx'}]}}}}


def change(before, after, actions=('update',), address='azurerm_container_app.worker', unknown=None):
    return {'address': address, 'type': address.split('.')[0],
            'change': {'actions': list(actions), 'before': before, 'after': after, 'after_unknown': unknown or {}}}


class ReleaseTests(unittest.TestCase):
    def check(self, item, new=()):
        pipeline.check_release([item], SERVICES, set(new))

    def test_images_may_change(self):
        self.check(change(worker(), worker(NEW), unknown={'latest_revision_name': True}))
        self.check(change(admin(), admin(NEW, ['by-hand']), address='azapi_resource.admin', unknown={'output': True}))

    def test_an_empty_setting_equals_a_missing_one(self):
        self.check(change(worker(secret=[{'value': None}]), worker(NEW, secret=[{'value': ''}])))

    def test_other_settings_need_an_infrastructure_change(self):
        for item in (
                change(worker(), worker(NEW, tags={'a': 'b'})),
                change(admin(), admin(NEW, port=9090), address='azapi_resource.admin'),
                change(worker(), worker(NEW), unknown={'identity': True}),
                change(None, worker(NEW), ['create']),
                change(worker(), None, ['delete']),
                change(worker(), worker(NEW), ['delete', 'create'])):
            with self.subTest(item['change']['actions']), self.assertRaises(PipelineError):
                self.check(item)

    def test_the_router_image_is_infrastructure(self):
        after = admin()
        after['body']['properties']['template']['containers'][1]['image'] = 'other'
        with self.assertRaises(PipelineError):
            self.check(change(admin(), after, address='azapi_resource.admin'))

    def test_a_new_app_leaves_its_placeholder(self):
        address = 'azurerm_container_app.service["reports"]'
        before = {'secret': [], 'ingress': [], 'template': [{'min_replicas': 0}]}
        after = {'secret': [{'name': 'x'}], 'ingress': [], 'template': [{'min_replicas': 1}]}
        self.check(change(before, after, address=address), new=['reports'])
        with self.assertRaises(PipelineError):
            self.check(change(before, after, address=address))
        with self.assertRaises(PipelineError):
            self.check(change(before, {**after, 'ingress': [{'external_enabled': True}]}, address=address), new=['reports'])


    def test_a_new_apps_settings_need_an_infrastructure_change(self):
        item = change({'input': {'min_replicas': 1}}, {'input': {'min_replicas': 9}}, address='terraform_data.service["reports"]')
        with self.assertRaises(PipelineError):
            self.check(item, new=['reports'])

    def test_the_whole_release_is_checked_before_the_migration(self):
        images = {name: f'ghcr.io/chanakya-net/sankrav.messages/{name}@sha256:{"a" * 64}' for name in SERVICES}
        blocked = {'resource_changes': [change(worker(), worker(NEW, tags={'a': 'b'}))]}
        with tempfile.TemporaryDirectory() as folder, mock.patch.multiple(
                pipeline, read_services=lambda: SERVICES, read_state=lambda _: worker(), make_plan=lambda *_, **__: blocked,
                apply_plan=mock.DEFAULT, migrate=mock.DEFAULT) as calls:
            path = Path(folder) / 'images.json'
            path.write_text(json.dumps(images))
            with self.assertRaises(PipelineError):
                pipeline.release_command(path)
            calls['apply_plan'].assert_not_called()
            calls['migrate'].assert_not_called()


class InfrastructureTests(unittest.TestCase):
    def test_domains_bound_by_hand_need_no_approval(self):
        plan = {'resource_changes': [change(admin(), admin(domains=['by-hand']), address='azapi_resource.admin')]}
        self.assertEqual([], pipeline.changes(plan))

    def test_unknown_settings_still_count(self):
        plan = {'resource_changes': [change(worker(), worker(), unknown={'identity': True})]}
        self.assertEqual(1, len(pipeline.changes(plan)))

    def test_vault_and_foreign_changes_are_refused(self):
        vault = change({}, {'sku_name': 'premium'}, address='azurerm_key_vault.messaging')
        app = change({}, {}, ['delete'], address='azurerm_container_app.service["reports"]')
        broker = change({}, {}, ['delete', 'create'], address='azurerm_linux_virtual_machine.broker')
        pipeline.check_infrastructure('messaging', [app])
        for target, item in (('messaging', vault), ('rabbitmq', app), ('rabbitmq', broker)):
            with self.assertRaises(PipelineError):
                pipeline.check_infrastructure(target, [item])

    def test_only_the_vault_roles_may_be_granted(self):
        for role, allowed in (('Key Vault Secrets User', True), ('Storage File Data SMB MI Admin', False), (None, False)):
            item = change(None, {'role_definition_name': role}, ['create'], address='azurerm_role_assignment.x')
            self.assertEqual(allowed, pipeline.permitted('messaging', item))

    def test_running_images_ignore_placeholders_and_other_containers(self):
        waiting = {'name': 'reports', 'image': f'{pipeline.PLACEHOLDER}@sha256:0'}
        self.assertEqual({'admin': OLD, 'worker': OLD}, pipeline.running_images([worker(), admin(), waiting], SERVICES))

    def test_a_running_image_cannot_change(self):
        state, planned = worker(), worker(f'{pipeline.PLACEHOLDER}@sha256:0')
        with mock.patch.multiple(
                pipeline, read_services=lambda: SERVICES, read_state=lambda _: state,
                make_plan=lambda *_, **__: {'planned_values': planned}), self.assertRaises(PipelineError):
            pipeline.plan_infrastructure('messaging', Path('plan'))

    def test_only_the_reviewed_changes_are_applied(self):
        item = change(worker(), worker(tags={'a': 'b'}))
        other = copy.deepcopy(item)
        other['change']['after']['tags']['a'] = 'c'
        with mock.patch.object(pipeline, 'plan_infrastructure', return_value=[other]), \
                mock.patch.object(pipeline, 'apply_plan') as apply:
            with self.assertRaises(PipelineError):
                pipeline.apply_command('messaging', pipeline.digest([item]))
            apply.assert_not_called()
            pipeline.apply_command('messaging', pipeline.digest([other]))
            apply.assert_called_once()

    def test_summary_names_settings_without_values(self):
        line = pipeline.describe(change(worker(tags={'a': 'before'}), worker(tags={'a': 'after'})))
        self.assertIn('`tags.a`', line)
        self.assertNotIn('after', line)

    def test_the_summary_shows_the_settings_of_a_changed_app(self):
        services = {'reports': {'app': {'port': 8080}}}
        with mock.patch.object(pipeline, 'read_services', return_value=services):
            for address, shown in (('service["reports"]', True), ('service_secret["reports/key"]', False)):
                item = change(None, {'input': {}}, ['create'], address=f'terraform_data.{address}')
                self.assertEqual(shown, '"port": 8080' in '\n'.join(pipeline.app_settings(item)))
            removed = change({'input': {}}, None, ['delete'], address='terraform_data.service["old"]')
            self.assertEqual([], pipeline.app_settings(removed))

    def test_public_logs_hide_identifiers(self):
        text = pipeline.redact('id 0f5d79f2-1935-478f-ae6c-b0d340ea7786 from 10.82.0.4')
        self.assertEqual('id <id> from <ip>', text)


class ServiceTests(unittest.TestCase):
    def read(self, extra=None, unlisted=()):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            services = {name: {'dockerfile': f'src/backend/src/{name}/Dockerfile'} for name in pipeline.CORE}
            services.update(extra or {})
            for name in {*services, *unlisted}:
                file = root / f'src/backend/src/{name}/Dockerfile'
                file.parent.mkdir(parents=True)
                file.touch()
            path = root / 'services.json'
            path.write_text(json.dumps(services))
            return pipeline.read_services(path, root)

    def test_the_real_list_is_valid(self):
        self.assertLessEqual(pipeline.CORE, set(pipeline.read_services()))

    def test_a_new_app_is_accepted(self):
        app = {'port': 8080, 'health_path': '/health/ready', 'secrets': {'KEY': 'reports-key'}}
        self.assertIn('reports', self.read({'reports': {'dockerfile': 'src/backend/src/reports/Dockerfile', 'app': app}}))

    def test_mistakes_are_refused(self):
        file = 'src/backend/src/{}/Dockerfile'
        for name, service in (
                ('reports', {'dockerfile': file.format('reports')}),
                ('reports', {'dockerfile': 'missing', 'app': {}}),
                ('reports', {'dockerfile': file.format('reports'), 'app': {'replicas': 1}}),
                ('reports', {'dockerfile': file.format('reports'), 'app': {'external': True}}),
                ('two--dashes', {'dockerfile': file.format('two--dashes'), 'app': {}}),
                ('reports', {'dockerfile': file.format('reports'), 'app': {'secrets': {'KEY': 'Upper-Case'}}}),
                ('router', {'dockerfile': file.format('router'), 'app': {}}),
                ('much-too-long-name', {'dockerfile': file.format('much-too-long-name'), 'app': {}})):
            with self.subTest(service), self.assertRaises(PipelineError):
                self.read({name: service})

    def test_a_forgotten_dockerfile_is_reported(self):
        with self.assertRaisesRegex(PipelineError, 'reports'):
            self.read(unlisted=['reports'])


class HealthTests(unittest.TestCase):
    def test_the_old_revision_is_not_mistaken_for_the_new_one(self):
        images = {'worker': 'ghcr.io/chanakya-net/sankrav.messages/worker@sha256:new'}
        for ready, running, expected in (('b', images['worker'], True), ('a', images['worker'], False),
                                         ('b', 'ghcr.io/chanakya-net/sankrav.messages/worker@sha256:old', False)):
            with mock.patch.object(pipeline, 'latest', return_value={'latest': 'b', 'ready': ready}), \
                    mock.patch.object(pipeline, 'revision_images', return_value=[running, 'docker.io/nginx']):
                self.assertEqual(expected, pipeline.healthy('app', images))


if __name__ == '__main__':
    unittest.main()
