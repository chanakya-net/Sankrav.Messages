"""Container Apps Job test. Uses Worker credentials, never management access."""
import base64
import hashlib
import hmac
import logging
import os
import secrets
import ssl
import time

import pika

logging.disable(logging.CRITICAL)
host = "rabbitmq-dev.sankrav.com"
key = bytes.fromhex(os.environ["Applications__AgentKey"])
nonce_prefix = secrets.token_hex(12)
application = "check-" + nonce_prefix
exchange = "dev-utility-v2-" + application
principal = "mb-" + secrets.token_hex(16)
password = secrets.token_hex(32)


def connect(uri):
    cfg = pika.URLParameters(uri)
    if not uri.startswith("amqps://") or cfg.host != host:
        raise ValueError("Unexpected TLS target")
    cfg.ssl_options = pika.SSLOptions(ssl.create_default_context(), host)
    cfg.socket_timeout = 6
    cfg.stack_timeout = 10
    return pika.BlockingConnection(cfg)


def signed(body):
    return body + b"|" + hmac.digest(key, body, "sha256").hex().encode()


def submit(control, operation, digest):
    nonce = secrets.token_hex(16)
    queue = "mb.reply." + nonce
    control.queue_declare(queue, exclusive=True, auto_delete=True)
    request = signed(f"mb1|{nonce}|{int(time.time())}|{operation}|{principal}|{application}|{digest}".encode())
    control.basic_publish("mb.commands", "change", request,
                          pika.BasicProperties(delivery_mode=2, expiration="8000"), mandatory=True)
    expected = signed(f"ack1|{hashlib.sha256(request).hexdigest()}|ok".encode())
    for _ in range(80):
        delivery, _, response = control.basic_get(queue, auto_ack=True)
        if delivery:
            if not secrets.compare_digest(response, expected):
                raise RuntimeError("Invalid acknowledgement")
            return
        time.sleep(0.1)
    raise TimeoutError("No acknowledgement")


def run():
    client = connect(os.environ["Applications__AgentUri"])
    controller = client.channel()
    controller.confirm_delivery()
    worker = connect(os.environ["RabbitMq__ConnectionString"])
    route = worker.channel()
    route.exchange_declare(exchange, exchange_type="fanout", auto_delete=True)
    queue = route.queue_declare("", exclusive=True).method.queue
    route.queue_bind(queue, exchange)
    salt = secrets.token_bytes(4)
    digest = base64.b64encode(salt + hashlib.sha256(salt + password.encode()).digest()).decode()
    try:
        submit(controller, "ensure", digest)
        publisher = connect(f"amqps://{principal}:{password}@{host}:5671/dev")
        try:
            channel = publisher.channel()
            channel.confirm_delivery()
            channel.basic_publish(exchange, "", b"synthetic", mandatory=True)
            if route.basic_get(queue, auto_ack=True)[2] != b"synthetic":
                raise RuntimeError("Missing synthetic message")
        finally:
            publisher.close()
    finally:
        submit(controller, "retire", "-")
        worker.close()
        client.close()
    print("AZURE_AGENT_PROBE_OK")


if __name__ == "__main__":
    try:
        run()
    except Exception as problem:
        print("Provisioning probe failed:", type(problem).__name__)
        raise SystemExit(1) from None
