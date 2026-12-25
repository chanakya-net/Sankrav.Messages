from contextlib import closing
import copy
from datetime import datetime, timezone
import json
import sqlite3
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

from backup import KEEP, OWN_ACCOUNTS, export, next_export

ACTIVE = "mb-" + "a" * 32
RETIRED = "mb-" + "b" * 32
LEDGER = [(ACTIVE, "shop", 0), (RETIRED, "shop", 1)]


def account(name, tags=()):
    return {"name": name, "password_hash": "hash", "tags": list(tags)}


def permission(name, app="shop", vhost="dev"):
    return {"user": name, "vhost": vhost, "configure": "^$", "read": "^$", "write": f"^dev-utility-v2-{app}$"}


BROKER = {
    "vhosts": [{"name": "dev"}, {"name": "mb-control-dev"}],
    "users": [account(name, ["administrator"] if name == "sankrav-provisioner" else []) for name in sorted(OWN_ACCOUNTS)]
    + [account(ACTIVE)],
    "permissions": [permission(ACTIVE)],
    "queues": [{"vhost": "mb-control-dev", "name": "mb.requests"}],
    "bindings": [{"vhost": "mb-control-dev", "source": "mb.commands", "destination": "mb.requests"}],
}


def at(text):
    return datetime.strptime(text, "%Y-%m-%d %H:%M").replace(tzinfo=timezone.utc)


class BackupTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.files = Path(temp.name)
        (self.files / "agent").mkdir()
        with closing(sqlite3.connect(self.files / "agent/registry.sqlite3")) as ledger, ledger:
            ledger.execute("CREATE TABLE seen(nonce TEXT)")
            ledger.execute("CREATE TABLE accounts(name TEXT, app TEXT, retired INTEGER)")
            ledger.executemany("INSERT INTO accounts VALUES(?, ?, ?)", LEDGER)

    def export(self, time="2026-12-25 19:30", broker=BROKER):
        return export(self.files, at(time), lambda *_: broker)

    def exports(self):
        return sorted(path.name for path in (self.files / "backup").iterdir())

    def refuse(self, reason, change):
        broker = copy.deepcopy(BROKER)
        change(broker)
        with self.assertRaisesRegex(ValueError, reason):
            self.export(broker=broker)
        self.assertEqual(["unfinished"], self.exports())

    def test_export_holds_accounts_and_ledger(self):
        folder = self.export()
        self.assertEqual("20261225T193000Z", folder.name)
        self.assertEqual(BROKER, json.loads((folder / "definitions.json").read_text()))
        with closing(sqlite3.connect(folder / "registry.sqlite3")) as ledger:
            self.assertEqual(LEDGER, ledger.execute("SELECT * FROM accounts").fetchall())

    def test_account_that_was_retired_meanwhile(self):
        self.refuse("not active in the ledger", lambda broker: broker["users"].append(account(RETIRED)))

    def test_unknown_account(self):
        self.refuse("not active in the ledger", lambda broker: broker["users"].append(account("guest")))

    def test_account_that_worker_still_has_to_create(self):
        self.export(broker={**BROKER, "users": BROKER["users"][:-1], "permissions": []})
        self.assertEqual(["20261225T193000Z"], self.exports())

    def test_missing_own_account(self):
        self.refuse("own accounts", lambda broker: broker["users"].pop(0))

    def test_second_administrator(self):
        self.refuse("special rights", lambda broker: broker["users"][-1].update(tags=["management"]))

    def test_viewer_is_left_out(self):
        nothing = {"user": "viewer", "vhost": "dev", "configure": "^$", "read": "^$", "write": "^$"}
        broker = {
            **BROKER,
            "users": [*BROKER["users"], account("viewer", ["monitoring"])],
            "permissions": [*BROKER["permissions"], nothing],
        }
        self.assertEqual(BROKER, json.loads((self.export(broker=broker) / "definitions.json").read_text()))

    def test_viewer_with_other_rights(self):
        reading = {"user": "viewer", "vhost": "dev", "configure": "^$", "read": ".*", "write": "^$"}
        self.refuse("more than look", lambda broker: broker["users"].append(account("viewer", ["administrator"])))
        self.refuse("more than look", lambda broker: broker["users"].append(account("viewer")))
        self.refuse("more than look", lambda broker: broker["permissions"].append(reading))

    def test_other_permissions(self):
        self.refuse("other permissions", lambda broker: broker["permissions"].append(permission(ACTIVE, vhost="mb-control-dev")))
        self.refuse("other permissions", lambda broker: broker.update(permissions=[permission(ACTIVE, app="garage")]))

    def test_missing_control_parts(self):
        self.refuse("virtual host", lambda broker: broker["vhosts"].pop())
        self.refuse("queue of the agent is missing", lambda broker: broker["queues"].clear())
        self.refuse("way to the queue", lambda broker: broker["bindings"].clear())

    def test_damaged_ledger(self):
        ledger = self.files / "agent/registry.sqlite3"
        ledger.write_bytes(ledger.read_bytes()[:-2048])
        with self.assertRaises((ValueError, sqlite3.DatabaseError)):
            self.export()
        self.assertEqual(["unfinished"], self.exports())

    def test_agent_starts_only_with_a_complete_ledger(self):
        def start():
            script = Path(__file__).with_name("ledger.py")
            environment = {"STATE_DIRECTORY": str(self.files / "agent")}
            return subprocess.run([sys.executable, script], env=environment, capture_output=True, text=True)

        ledger = self.files / "agent/registry.sqlite3"
        self.assertEqual(0, start().returncode)
        with closing(sqlite3.connect(ledger)) as database, database:
            database.execute("DROP TABLE seen")
        self.assertIn("other tables", start().stderr)
        ledger.write_bytes(b"no database at all" * 100)
        self.assertIn("cannot be used", start().stderr)
        ledger.unlink()
        self.assertIn("cannot be used", start().stderr)
        self.assertFalse(ledger.exists())

    def test_failure_leaves_earlier_exports(self):
        self.export()
        with self.assertRaises(ValueError):
            self.export("2026-12-26 19:30", {**BROKER, "vhosts": [{"name": "/"}]})
        self.assertEqual(["20261225T193000Z", "unfinished"], self.exports())

    def test_only_the_newest_exports_stay(self):
        for day in range(1, KEEP + 3):
            self.export(f"2026-12-{day:02} 19:30")
        self.assertEqual(["20261203T193000Z", "20261204T193000Z", "20261205T193000Z"], self.exports())

    def test_next_export_is_before_the_daily_copy(self):
        self.assertEqual(at("2026-12-25 19:30"), next_export(at("2026-12-25 19:29")))
        self.assertEqual(at("2026-12-26 19:30"), next_export(at("2026-12-25 19:30")))


if __name__ == "__main__":
    unittest.main()
