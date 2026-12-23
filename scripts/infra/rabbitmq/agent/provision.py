"""Dedicated Dev control plane. Only the two fixed operations below reach loopback."""
import base64
import hashlib
import hmac
import http.client
import json
import logging
import os
from pathlib import Path
import re
import signal
import socket
import sqlite3
import ssl
import time

import pika

HOST = os.getenv("BROKER_TLS_NAME", "rabbitmq-dev.sankrav.com")
TLS = ssl.create_default_context()
CONTROL = "mb-control-dev"
REQUEST = "mb.requests"
REPLY = "mb.reply."
CREDENTIALS = Path(os.getenv("CREDENTIALS_DIRECTORY", "/srv/sankrav-broker/credentials"))
WINDOW = 30
FUTURE = 15


def secret(name):
    return (CREDENTIALS / name).read_text().strip()


class Management(http.client.HTTPSConnection):
    def connect(self):
        local = socket.create_connection(("127.0.0.1", self.port), 3)
        self.sock = TLS.wrap_socket(local, server_hostname=HOST)


def manage(method, path, body=None):
    auth = base64.b64encode(("sankrav-provisioner:" + secret("sankrav-provisioner")).encode()).decode()
    client = Management(HOST, int(os.getenv("MANAGEMENT_PORT", "15671")), context=TLS, timeout=3)
    try:
        client.request(method, "/api/" + path, json.dumps(body) if body is not None else None,
                       {"Authorization": "Basic " + auth, "Content-Type": "application/json"})
        response = client.getresponse()
        if response.status == 404 and method in ("GET", "DELETE"):
            return None
        if response.status not in (200, 201, 204):
            raise RuntimeError("Management request failed")
        data = response.read()
        return json.loads(data) if data else True
    finally:
        client.close()


def connect(user, vhost=CONTROL, password=None):
    return pika.BlockingConnection(pika.ConnectionParameters(
        "127.0.0.1", int(os.getenv("AMQP_PORT", "5671")), vhost,
        credentials=pika.PlainCredentials(user, password or secret(user)),
        ssl_options=pika.SSLOptions(TLS, HOST), heartbeat=30,
        socket_timeout=5, blocked_connection_timeout=8))


def sign(key, body):
    return body + b"|" + hmac.digest(key, body, "sha256").hex().encode()


def decode(key, wire, now):
    if len(wire) > 384:
        return None
    body, _, _ = wire.rpartition(b"|")
    if not hmac.compare_digest(wire, sign(key, body)):
        return None
    match = re.fullmatch(
        rb"mb1\|([a-f0-9]{32})\|([0-9]{10})\|(ensure|retire)\|(mb-[0-9a-f]{32})\|([a-z][a-z0-9-]{0,39})\|([A-Za-z0-9+/]{48}|-)", body)
    if not match:
        return None
    nonce, timestamp, operation, user, app, digest = (v.decode("ascii") for v in match.groups())
    if not now - WINDOW <= int(timestamp) <= now + FUTURE or (operation == "retire") != (digest == "-"):
        return None
    return nonce, operation, user, app, digest


class Registry:
    def __init__(self, path, key, api=manage):
        if len(key) != 32:
            raise ValueError("Invalid agent key")
        self.key = key
        self.api = api
        self.db = sqlite3.connect(path)
        self.db.executescript("""
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=FULL;
            CREATE TABLE IF NOT EXISTS seen(nonce TEXT PRIMARY KEY, expires INTEGER);
            CREATE TABLE IF NOT EXISTS accounts(
                name TEXT PRIMARY KEY, app TEXT NOT NULL, fingerprint TEXT NOT NULL, retired INTEGER NOT NULL);
        """)

    def matches_retirement(self, principal, user, app):
        # A restored broker may predate the local ledger. Only retire an
        # untagged principal with exactly this one application permission.
        if principal.get("tags") not in ([], ""):
            return False
        permissions = self.api("GET", "users/" + user + "/permissions")
        if not permissions or len(permissions) != 1:
            return False
        expected = {"vhost": "dev", "user": user, "configure": "^$", "read": "^$",
                    "write": "^dev-utility-v2-" + app + "$"}
        return all(permissions[0].get(k) == v for k, v in expected.items())

    def apply(self, operation, user, app, digest):
        # Commit a retirement fence before deleting. A delayed ensure can
        # never recreate the retired user, even across an agent restart.
        with self.db:
            row = self.db.execute("SELECT app,fingerprint,retired FROM accounts WHERE name=?", (user,)).fetchone()
            if row and row[0] != app:
                raise ValueError("Invalid application binding")
            path = "users/" + user
            fingerprint = hashlib.sha256(digest.encode()).hexdigest()
            if not row:
                principal = self.api("GET", path)
                if principal is not None and not (operation == "retire" and
                                                  self.matches_retirement(principal, user, app)):
                    raise ValueError("Unmanaged principal")
                self.db.execute("INSERT INTO accounts VALUES(?,?,?,0)", (user, app, fingerprint))
            if operation == "retire":
                self.db.execute("UPDATE accounts SET retired=1 WHERE name=?", (user,))
            elif row and (row[2] or row[1] != fingerprint):
                raise ValueError("Invalid credential generation")

        if operation == "retire":
            self.api("DELETE", path)
            return
        self.api("PUT", path, {"password_hash": digest, "hashing_algorithm": "rabbit_password_hashing_sha256", "tags": []})
        self.api("PUT", "permissions/dev/" + user, {
            "configure": "^$", "read": "^$", "write": "^dev-utility-v2-" + app + "$"})

    def handle(self, wire):
        now = int(time.time())
        request = decode(self.key, wire, now)
        if request is None:
            return None
        nonce, *args = request
        with self.db:
            self.db.execute("DELETE FROM seen WHERE expires < ?", (now,))
            if not self.db.execute("INSERT OR IGNORE INTO seen VALUES(?,?)", (nonce, now + WINDOW + FUTURE)).rowcount:
                return None
        try:
            self.apply(*args)
            result = "ok"
        except (ValueError, RuntimeError, OSError, http.client.HTTPException) as error:
            logging.warning("Provisioning failed (%s)", type(error).__name__)
            result = "failed"
        return nonce, sign(self.key, f"ack1|{hashlib.sha256(wire).hexdigest()}|{result}".encode())


def serve():
    registry = Registry(Path(os.environ["STATE_DIRECTORY"]) / "registry.sqlite3",
                        bytes.fromhex(secret("agent-key")))
    connection = connect("mb-agent")
    channel = connection.channel()
    channel.basic_qos(prefetch_count=1)
    channel.confirm_delivery()

    def receive(ch, method, _properties, body):
        reply = registry.handle(body)
        if reply:
            nonce, message = reply
            # The caller may have timed out. The DB reconciler will reissue
            # the same desired state using a fresh nonce and reply queue.
            ch.basic_publish("", REPLY + nonce, message)
        ch.basic_ack(method.delivery_tag)

    channel.basic_consume(REQUEST, receive)
    logging.warning("Provisioning agent ready")
    signal.signal(signal.SIGTERM, lambda *_: connection.add_callback_threadsafe(channel.stop_consuming))
    try:
        channel.start_consuming()
    finally:
        registry.db.close()
        if connection.is_open:
            connection.close()


if __name__ == "__main__":
    logging.getLogger("pika").setLevel(logging.CRITICAL)
    try:
        serve()
    except Exception as failure:
        logging.error("Agent stopped (%s)", type(failure).__name__)
        raise SystemExit(1) from None
