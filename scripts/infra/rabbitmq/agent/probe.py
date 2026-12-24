"""Synthetic test against the running agent, using the same constraints as Worker."""
import base64
import hashlib
import secrets
import time

import pika
from provision import REPLY, connect, manage, secret, sign


def change(channel, operation, user, app, digest="-", expected="ok"):
    key = bytes.fromhex(secret("agent-key"))
    nonce = secrets.token_hex(16)
    body = f"mb1|{nonce}|{int(time.time())}|{operation}|{user}|{app}|{digest}".encode()
    wire = sign(key, body)
    queue = REPLY + nonce
    channel.queue_declare(queue, exclusive=True, auto_delete=True)
    channel.basic_publish("mb.commands", "change", wire,
                          pika.BasicProperties(delivery_mode=2, expiration="8000"), mandatory=True)
    for _ in range(80):
        delivery, _, response = channel.basic_get(queue, auto_ack=True)
        if delivery:
            if not secrets.compare_digest(response, sign(key, f"ack1|{hashlib.sha256(wire).hexdigest()}|{expected}".encode())):
                raise RuntimeError("Invalid provisioning acknowledgement")
            return
        time.sleep(0.1)
    raise TimeoutError("No acknowledgement")


def credentials():
    password = secrets.token_hex(32)
    salt = secrets.token_bytes(4)
    digest = base64.b64encode(salt + hashlib.sha256(salt + password.encode()).digest()).decode()
    return "mb-" + secrets.token_hex(16), password, digest


def verify():
    app = "probe-" + secrets.token_hex(10)
    exchange = "dev-utility-v2-" + app
    original, first_password, first_hash = credentials()
    replacement, second_password, second_hash = credentials()
    connection = connect("mb-controller")
    ch = connection.channel()
    ch.confirm_delivery()
    data = connect("sankrav-worker", "dev")
    topology = data.channel()
    topology.exchange_declare(exchange, exchange_type="fanout", auto_delete=True)
    queue = topology.queue_declare("", exclusive=True).method.queue
    topology.queue_bind(queue, exchange)
    try:
        change(ch, "ensure", original, app, first_hash)
        change(ch, "ensure", original, app, first_hash)
        first = connect(original, "dev", first_password)
        try:
            producer = first.channel()
            producer.confirm_delivery()
            producer.basic_publish(exchange, "", b"test", mandatory=True)
            if topology.basic_get(queue, auto_ack=True)[2] != b"test":
                raise RuntimeError("Routing error")
            try:
                producer.basic_get(queue)
            except pika.exceptions.ChannelClosedByBroker as exc:
                if exc.reply_code != 403:
                    raise
            else:
                raise RuntimeError("Expected read denial")
        finally:
            first.close()
        change(ch, "ensure", replacement, app, second_hash)
        change(ch, "retire", original, app)
        change(ch, "ensure", original, app, first_hash, "failed")
        if manage("GET", "users/" + original) is not None:
            raise RuntimeError("Retired user restored")
        second = connect(replacement, "dev", second_password)
        second.close()
        print("Create, idempotent retry, scoped publish, read denial, rotate and retirement fence verified")
    finally:
        for name in (original, replacement):
            try:
                change(ch, "retire", name, app)
            finally:
                if manage("GET", "users/" + name) is not None:
                    manage("DELETE", "users/" + name)
        connection.close()
        data.close()
    print("AGENT_PROBE_OK")


if __name__ == "__main__":
    verify()
