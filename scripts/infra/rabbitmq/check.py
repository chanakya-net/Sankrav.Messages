#!/usr/bin/python3
"""Run on the broker VM with prepare before power off and verify after restart."""
import base64
import http.client
import json
import os
from pathlib import Path
import secrets
import socket
import ssl
import sys
import time

import pika

HOST = "rabbitmq-dev.sankrav.com"
ROOT = Path("/srv/sankrav-broker")
MARKER = ROOT / "restart-probe"
AUTH = ROOT / "credentials"
CONTEXT = ssl.create_default_context()


def password(user):
    return (AUTH / user).read_text().strip()


class LocalManagement(http.client.HTTPSConnection):
    def connect(self):
        local = socket.create_connection(("127.0.0.1", 15671), 10)
        self.sock = CONTEXT.wrap_socket(local, server_hostname=HOST)


def manage(method, path, body=None):
    user = "sankrav-provisioner"
    auth = base64.b64encode(f"{user}:{password(user)}".encode()).decode()
    headers = {"Authorization": "Basic " + auth, "Content-Type": "application/json"}
    client = LocalManagement(HOST, 15671, context=CONTEXT, timeout=10)
    try:
        client.request(method, "/api/" + path, json.dumps(body) if body else None, headers)
        response = client.getresponse()
        if response.status not in (200, 201, 204):
            raise RuntimeError(f"management {method} failed with {response.status}")
        raw = response.read()
        return json.loads(raw) if raw else None
    finally:
        client.close()


def connect(user, secret):
    return pika.BlockingConnection(pika.ConnectionParameters(
        host="127.0.0.1", port=5671, virtual_host="dev",
        credentials=pika.PlainCredentials(user, secret),
        ssl_options=pika.SSLOptions(CONTEXT, HOST), socket_timeout=10))


def prepare(channel):
    name = "dev-check-" + secrets.token_hex(10)
    secret = secrets.token_hex(32)
    with MARKER.open("x") as marker:
        marker.write(name)
    channel.exchange_declare(exchange=name, exchange_type="direct", durable=True)
    channel.queue_declare(queue=name, durable=True)
    channel.queue_bind(queue=name, exchange=name, routing_key=name)
    manage("PUT", "users/" + name, {"password": secret, "tags": []})
    try:
        manage("PUT", "permissions/dev/" + name, {
            "configure": "^$", "read": "^$", "write": "^" + name + "$"})
        publisher = connect(name, secret)
        try:
            pub = publisher.channel()
            pub.confirm_delivery()
            pub.basic_publish(name, name, name.encode(), pika.BasicProperties(delivery_mode=2), mandatory=True)
            try:
                pub.basic_get(name)
            except pika.exceptions.ChannelClosedByBroker as exc:
                if exc.reply_code != 403:
                    raise
                print("Publisher confirmed, read denied (403)")
            else:
                raise RuntimeError("Publisher could consume")
        finally:
            publisher.close()
    finally:
        manage("DELETE", "users/" + name)
    print("Publisher revoked. Durable restart probe queued.")


def verify(channel):
    name = MARKER.read_text().strip()
    if not name.startswith("dev-check-") or len(name) != 30:
        raise RuntimeError("Unexpected probe name")
    delivery, _, body = channel.basic_get(name)
    if not delivery or body != name.encode():
        raise RuntimeError("Missing restart probe")
    channel.basic_ack(delivery.delivery_tag)
    channel.queue_delete(name, if_empty=True)
    channel.exchange_delete(name, if_unused=True)
    MARKER.unlink()
    print("Durable message verified and probe removed")


if __name__ == "__main__":
    os.umask(0o077)
    for attempt in range(24):
        try:
            worker = connect("sankrav-worker", password("sankrav-worker"))
            break
        # The Docker proxy can accept TCP briefly while Erlang is still
        # starting its listener. Never bypass certificate verification.
        except (pika.exceptions.AMQPConnectionError, ssl.SSLEOFError, ConnectionResetError):
            if attempt == 23:
                raise
            time.sleep(3)
    try:
        info = manage("GET", "overview")
        print("Trusted TLS on AMQPS and management HTTPS. RabbitMQ", info["rabbitmq_version"],
              "Erlang", info["erlang_version"])
        {"prepare": prepare, "verify": verify, "health": lambda _: None}[sys.argv[1]](worker.channel())
        print("PROBE_OK")
    finally:
        worker.close()
