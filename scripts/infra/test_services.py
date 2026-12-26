"""Check that a mistake in the list of images stops the build."""

import json
import tempfile
import unittest
from pathlib import Path

import services
from services import ServicesError


class ServiceTests(unittest.TestCase):
    def read(self, extra=None, unlisted=()):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            listed = {name: {'dockerfile': f'src/backend/src/{name}/Dockerfile'} for name in services.CORE}
            listed.update(extra or {})
            for name in {*listed, *unlisted}:
                file = root / f'src/backend/src/{name}/Dockerfile'
                file.parent.mkdir(parents=True)
                file.touch()
            path = root / 'services.json'
            path.write_text(json.dumps(listed))
            return services.read_services(path, root)

    def test_the_real_list_is_valid(self):
        self.assertLessEqual(services.CORE, set(services.read_services()))

    def test_a_new_app_is_accepted(self):
        self.assertIn('reports', self.read({'reports': {'dockerfile': 'src/backend/src/reports/Dockerfile'}}))

    def test_mistakes_are_refused(self):
        file = 'src/backend/src/{}/Dockerfile'
        for name, service in (
                ('reports', {}),
                ('reports', {'dockerfile': 'missing'}),
                ('reports', {'dockerfile': file.format('reports'), 'app': {'port': 8080}}),
                ('two--dashes', {'dockerfile': file.format('two--dashes')}),
                ('agent', {'dockerfile': file.format('agent')}),
                ('much-too-long-name', {'dockerfile': file.format('much-too-long-name')})):
            with self.subTest(service), self.assertRaises(ServicesError):
                self.read({name: service})

    def test_a_forgotten_dockerfile_is_reported(self):
        with self.assertRaisesRegex(ServicesError, 'reports'):
            self.read(unlisted=['reports'])


if __name__ == '__main__':
    unittest.main()
