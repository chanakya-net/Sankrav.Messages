import base64
import secrets
import tempfile
import time
import unittest
from pathlib import Path

from provision import Registry, sign


class AgentTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.path = Path(temp.name) / "db"
        self.key = secrets.token_bytes(32)
        self.user = "mb-" + secrets.token_hex(16)
        self.digest = base64.b64encode(secrets.token_bytes(36)).decode()
        self.calls = []
        self.restart()

    def restart(self):
        self.agent = Registry(self.path, self.key, lambda *args: self.calls.append(args))
        self.addCleanup(self.agent.db.close)

    def wire(self, op="ensure", user=None, app="my-shop", digest=None, skew=0):
        now = int(time.time()) + skew
        password_hash = digest or (self.digest if op == "ensure" else "-")
        return sign(self.key, f"mb1|{secrets.token_hex(16)}|{now}|{op}|{user or self.user}|{app}|{password_hash}".encode())

    def test_authentication_and_scope(self):
        good = self.wire()
        for invalid in (good[:-1], good.replace(b"my-shop", b"changed"), b"x"*512, self.wire(skew=-40),
                        self.wire(skew=20), self.wire(user="sankrav-worker"), self.wire(user="mb-controller"),
                        self.wire(app="a.*"), self.wire(app="a\n"), self.wire(digest="-"), self.wire("retire", digest=self.digest)):
            self.assertIsNone(self.agent.handle(invalid))
        self.assertFalse(self.calls)

    def test_replay_and_retry_across_restart(self):
        wire = self.wire()
        self.assertIn(b"|ok|", self.agent.handle(wire)[1])
        self.assertEqual(self.calls[-1][-1], {"read": "^$", "configure": "^$", "write": "^dev-utility-v2-my-shop$"})
        self.agent.db.close()
        self.restart()
        self.calls.clear()
        self.assertIsNone(self.agent.handle(wire))
        self.assertFalse(self.calls)
        self.assertIn(b"|ok|", self.agent.handle(self.wire())[1])

    def test_fence_survives_failed_deletion(self):
        self.agent.handle(self.wire())
        late = self.wire()
        self.agent.api = lambda *args: (_ for _ in ()).throw(TimeoutError())
        self.assertIn(b"|failed|", self.agent.handle(self.wire("retire"))[1])
        self.agent.db.close()
        self.restart()
        self.calls.clear()
        self.assertIn(b"|failed|", self.agent.handle(late)[1])
        self.assertFalse(self.calls)
        self.assertIn(b"|ok|", self.agent.handle(self.wire("retire"))[1])
        self.assertEqual(self.calls, [("DELETE", "users/" + self.user)])

    def test_retire_after_state_loss_requires_exact_permissions(self):
        grant = {"user": self.user, "vhost": "dev", "read": "^$", "configure": "^$",
                 "write": "^dev-utility-v2-my-shop$"}
        permissions = [grant, dict(grant, vhost="other")]

        def existing(method, path):
            self.calls.append((method, path))
            return permissions if path.endswith("/permissions") else {"tags": []}

        self.agent.api = existing
        self.assertIn(b"|failed|", self.agent.handle(self.wire("retire"))[1])
        self.assertFalse(any(op == "DELETE" for op, _ in self.calls))
        permissions.pop()
        self.assertIn(b"|ok|", self.agent.handle(self.wire("retire"))[1])
        self.assertEqual(self.calls[-1], ("DELETE", "users/" + self.user))

    def test_no_adoption_or_rebinding(self):
        self.agent.handle(self.wire())
        self.calls.clear()
        for cmd in (self.wire(app="other"), self.wire("retire", app="other"),
                    self.wire(digest=base64.b64encode(secrets.token_bytes(36)).decode())):
            self.assertIn(b"|failed|", self.agent.handle(cmd)[1])
        self.assertFalse(self.calls)
        self.agent.api = lambda *args: {"tags": ["administrator"]}
        for op in ("ensure", "retire"):
            self.assertIn(b"|failed|", self.agent.handle(self.wire(op, user="mb-" + "0"*32))[1])


if __name__ == "__main__":
    unittest.main()
