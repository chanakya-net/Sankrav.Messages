"""Exercise allowed and disallowed references without editing real project files."""

import tempfile
import unittest
from pathlib import Path

from dependencies import validate


class DependencyTests(unittest.TestCase):
    def check_edges(self, layer, reference):
        with tempfile.TemporaryDirectory() as folder:
            project = Path(folder).resolve() / f"MessageBridge.{layer}" / f"MessageBridge.{layer}.csproj"
            project.parent.mkdir()
            project.write_text(f"<Project><ItemGroup>{reference}</ItemGroup></Project>")
            return list(validate(project))

    def test_application_may_reference_domain(self):
        edge = r'<ProjectReference Include="..\MessageBridge.Domain\MessageBridge.Domain.csproj" />'
        self.assertEqual([], self.check_edges("Application", edge))

    def test_domain_cannot_reference_worker(self):
        edge = '<ProjectReference Include="../MessageBridge.Worker/MessageBridge.Worker.csproj" />'
        self.assertEqual(["Domain cannot depend on MessageBridge.Worker.csproj"], self.check_edges("Domain", edge))

    def test_transport_dependencies_stay_out_of_application(self):
        edge = '<PackageReference Include="masstransit.RabbitMQ" />'
        self.assertTrue(self.check_edges("Application", edge))
        self.assertEqual([], self.check_edges("Infrastructure", edge))


if __name__ == "__main__":
    unittest.main()
