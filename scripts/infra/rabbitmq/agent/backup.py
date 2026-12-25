"""Writes an export of the broker when it starts and every day at 01:00 in India: accounts, permissions, queues and the agent's ledger.

Messages are not part of it. The platform copies the newest export at 01:45, and refuses one that is older than a day. An export in
which the accounts and the ledger do not match is thrown away and made again: the agent may have changed an account meanwhile.
"""
from contextlib import closing
from datetime import datetime, timedelta, timezone
import json
import os
from pathlib import Path
import shutil
import signal
import sqlite3
import sys
import time

from ledger import check
from provision import CONTROL, REQUEST, manage

FILES = Path(os.getenv("FILES_DIRECTORY", "/files"))
DAILY = {"hour": 19, "minute": 30, "second": 0, "microsecond": 0}
RETRY_SECONDS = 60
KEEP = 3
ADMINISTRATOR = "sankrav-provisioner"
OWN_ACCOUNTS = {ADMINISTRATOR, "sankrav-worker", "mb-agent", "mb-controller"}
# The owner's account for RabbitMQ's own page. It sees queues and connections, but no message, and changes nothing.
VIEWER = "viewer"


def next_export(now):
    today = now.replace(**DAILY)
    return today if today > now else today + timedelta(days=1)


def copy_ledger(source, target):
    """Returns the application of each account that is not retired."""
    with closing(sqlite3.connect(f"{source.absolute().as_uri()}?mode=ro", uri=True)) as ledger, closing(sqlite3.connect(target)) as copy:
        ledger.backup(copy)
        check(copy)
        return dict(copy.execute("SELECT name, app FROM accounts WHERE retired = 0"))


def without_viewer(definitions):
    """An export never holds this account, so a restored broker has only the accounts that it needs."""
    tags = [user["tags"] for user in definitions["users"] if user["name"] == VIEWER]
    rights = [permission for permission in definitions["permissions"] if permission["user"] == VIEWER]
    if tags not in ([], [["monitoring"]]) or any(right[kind] != "^$" for right in rights for kind in ("configure", "read", "write")):
        raise ValueError("The viewer may do more than look")
    return {
        **definitions,
        "users": [user for user in definitions["users"] if user["name"] != VIEWER],
        "permissions": [permission for permission in definitions["permissions"] if permission["user"] != VIEWER],
    }


def check_accounts(definitions, active):
    """An account may be missing in the broker, because Worker creates it again. None may be there that the ledger does not allow."""
    tags = {user["name"]: user["tags"] for user in definitions["users"]}
    if not OWN_ACCOUNTS <= tags.keys():
        raise ValueError("One of the broker's own accounts is missing")
    if not tags.keys() - OWN_ACCOUNTS <= active.keys():
        raise ValueError("The broker has an account that is not active in the ledger")
    if [name for name, tag in tags.items() if tag] != [ADMINISTRATOR]:
        raise ValueError("Another account has special rights")
    for name in tags.keys() - OWN_ACCOUNTS:
        expected = {"user": name, "vhost": "dev", "configure": "^$", "read": "^$", "write": f"^dev-utility-v2-{active[name]}$"}
        if [permission for permission in definitions["permissions"] if permission["user"] == name] != [expected]:
            raise ValueError("An account has other permissions than its application")


def check_control(definitions):
    """Without these Worker could not create or retire an account after a restore."""
    if not {"dev", CONTROL} <= {vhost["name"] for vhost in definitions["vhosts"]}:
        raise ValueError("A virtual host is missing")
    if (CONTROL, REQUEST) not in {(queue["vhost"], queue["name"]) for queue in definitions["queues"]}:
        raise ValueError("The queue of the agent is missing")
    if (CONTROL, "mb.commands", REQUEST) not in {
            (binding["vhost"], binding["source"], binding["destination"]) for binding in definitions["bindings"]}:
        raise ValueError("The way to the queue of the agent is missing")


def export(files, now, api=manage):
    exports = files / "backup"
    unfinished = exports / "unfinished"
    shutil.rmtree(unfinished, ignore_errors=True)
    unfinished.mkdir(parents=True)
    definitions = without_viewer(api("GET", "definitions"))
    # The agent changes the ledger first when it retires an account, so read afterwards it shows every account that must not be here.
    active = copy_ledger(files / "agent/registry.sqlite3", unfinished / "registry.sqlite3")
    check_control(definitions)
    check_accounts(definitions, active)
    (unfinished / "definitions.json").write_text(json.dumps(definitions))
    finished = unfinished.rename(exports / now.strftime("%Y%m%dT%H%M%SZ"))
    for old in sorted(exports.glob("*Z"))[:-KEEP]:
        shutil.rmtree(old)
    return finished


def run():
    os.umask(0o077)
    # The first program of a container ignores this signal otherwise, and RabbitMQ would seem to stop slowly.
    signal.signal(signal.SIGTERM, lambda *_: sys.exit())
    while True:
        now = datetime.now(timezone.utc)
        try:
            print("Exported", export(FILES, now).name)
        except Exception as problem:
            # Only the messages of this file are known to hold nothing secret.
            print("The export failed:", problem if type(problem) is ValueError else type(problem).__name__)
            time.sleep(RETRY_SECONDS)
            continue
        time.sleep((next_export(now) - now).total_seconds())


if __name__ == "__main__":
    run()
