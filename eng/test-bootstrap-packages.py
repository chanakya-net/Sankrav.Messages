"""Offline fixtures for package trust boundaries. Run with python3 eng/test-bootstrap-packages.py."""
import hashlib
from io import BytesIO
import os
from pathlib import Path
import runpy
import tempfile
import unittest
from unittest.mock import Mock, patch


bootstrap = runpy.run_path(str(Path(__file__).with_name("bootstrap-packages.py")))["bootstrap"]
feed_spec = ("sdk", "Example", ("Example.Client", "Example.Contracts"))


class PackageTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        root = Path(directory.name)
        self.feed = root / "eng/sdk"
        self.feed.mkdir(parents=True)
        self.props = root / "src/backend/Directory.Packages.props"
        self.props.parent.mkdir(parents=True)
        self.props.write_text("<Project>" + "".join(
            f'<PackageVersion Include="{name}" Version="[2.3.4]" />' for name in feed_spec[2]
        ) + "</Project>")
        self.names = [f"{name}.2.3.4.nupkg" for name in feed_spec[2]]
        self.manifest = self.feed / "SHA256SUMS"
        self.manifest.write_text("".join(f"{hashlib.sha256(name.encode()).hexdigest()}  {name}\n" for name in self.names))
        self.requests = []

        def download(request, timeout):
            self.requests.append(request)
            if request.full_url.endswith("/index.json"):
                return BytesIO(b'{"resources":[{"@type":"PackageBaseAddress/3.0.0","@id":"https://nuget.pkg.github.com/chanakya-net/download"}]}')
            return BytesIO(next(name.encode() for name in self.names if request.full_url.lower().endswith(name.lower())))

        for context in (patch.dict(bootstrap.__globals__, ENG=root / "eng", urlopen=download),
                        patch.dict(os.environ, {"GITHUB_TOKEN": "fixture", "GITHUB_ACTOR": "example"}, clear=True)):
            context.start()
            self.addCleanup(context.stop)

    def test_local_uses_exact_release_files_then_offline_cache(self):
        bootstrap(*feed_spec, False)
        self.assertEqual([req.full_url for req in self.requests], [
            f"https://github.com/chanakya-net/Example/releases/download/packages-v2.3.4/{name}" for name in self.names
        ])
        self.assertTrue(all(not req.has_header("Authorization") for req in self.requests))
        self.requests.clear()
        bootstrap(*feed_spec, False)
        bootstrap(*feed_spec, True)
        self.assertFalse(self.requests)

    def test_registry_uses_non_redirecting_auth(self):
        os.environ["GITHUB_ACTIONS"] = "true"
        bootstrap(*feed_spec, False)
        self.assertEqual(len(self.requests), 3)
        for request in self.requests:
            self.assertTrue(request.full_url.startswith("https://nuget.pkg.github.com/chanakya-net/"))
            self.assertTrue(request.has_header("Authorization"))
            self.assertNotIn("Authorization", request.headers)

    def test_partial_download_and_wrong_hash_leave_no_installed_files(self):
        for failure in (OSError(), BytesIO(b"wrong")):
            responses = [BytesIO(self.names[0].encode()), failure]
            with patch.dict(bootstrap.__globals__, urlopen=Mock(side_effect=responses)):
                with self.assertRaises((OSError, SystemExit)):
                    bootstrap(*feed_spec, False)
            self.assertEqual(list(self.feed.iterdir()), [self.manifest])

    def test_stale_version_removed_only_after_success(self):
        previous = self.feed / "Example.Client.2.3.3.nupkg"
        previous.write_bytes(b"old")
        with self.assertRaises(SystemExit):
            bootstrap(*feed_spec, True)
        self.assertTrue(previous.exists())
        bootstrap(*feed_spec, False)
        self.assertFalse(previous.exists())

    def test_fork_uses_release_assets(self):
        os.environ.update(GITHUB_ACTIONS="true", GITHUB_TOKEN="")
        bootstrap(*feed_spec, False)
        self.assertTrue(all(req.full_url.startswith("https://github.com/") for req in self.requests))

    def test_invalid_local_cache_fails_before_network(self):
        with self.assertRaises(SystemExit):
            bootstrap(*feed_spec, True)
        path = self.feed / self.names[0]
        path.write_bytes(b"corrupt")
        with self.assertRaises(SystemExit):
            bootstrap(*feed_spec, False)
        path.unlink()
        path.symlink_to(self.manifest)
        with self.assertRaises(SystemExit):
            bootstrap(*feed_spec, False)
        self.assertFalse(self.requests)

    def test_unexpected_manifest_entries_fail_before_network(self):
        expected = self.manifest.read_text()
        for text in ("", expected + expected, expected.replace("Example.Client", "../Example.Client")):
            self.manifest.write_text(text)
            with self.assertRaises(SystemExit):
                bootstrap(*feed_spec, False)
        self.assertFalse(self.requests)

    def test_pin_change_requires_matching_manifest(self):
        self.props.write_text(self.props.read_text().replace("[2.3.4]", "[2.4.0]"))
        with self.assertRaises(SystemExit):
            bootstrap(*feed_spec, False)
        self.assertFalse(self.requests)


if __name__ == "__main__":
    unittest.main()
