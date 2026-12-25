"""Fails unless the agent's ledger is complete: python ledger.py

SQLite would silently make a new one if it were missing, and then accounts that were removed could come back.
"""
from contextlib import closing
import os
from pathlib import Path
import sqlite3
import sys

TABLES = {"accounts", "seen"}


def check(ledger):
    if ledger.execute("PRAGMA integrity_check").fetchone()[0] != "ok":
        raise ValueError("The ledger is damaged")
    if {name for (name,) in ledger.execute("SELECT name FROM sqlite_master WHERE type = 'table'")} != TABLES:
        raise ValueError("The ledger has other tables than it should")


if __name__ == "__main__":
    path = Path(os.environ["STATE_DIRECTORY"]).absolute() / "registry.sqlite3"
    try:
        with closing(sqlite3.connect(f"{path.as_uri()}?mode=rw", uri=True)) as registry:
            check(registry)
    except (ValueError, sqlite3.Error) as problem:
        sys.exit(f"The agent's ledger cannot be used: {problem}. See deploy/k3s/README.md.")
