"""One-time installation and idempotent repair. Run only as the broker operator."""
import os
import secrets

from provision import CREDENTIALS, CONTROL, REQUEST, manage, secret


def create_secret(name):
    path = CREDENTIALS / name
    if not path.exists():
        with path.open("x") as file:
            file.write(secrets.token_hex(32))
    if len(bytes.fromhex(secret(name))) != 32:
        raise ValueError("Invalid credential")


def install():
    os.umask(0o077)
    create_secret("agent-key")
    manage("PUT", "vhosts/" + CONTROL, {})
    scope = f"permissions/{CONTROL}/sankrav-provisioner"
    try:
        manage("PUT", scope, {"configure": "^mb[.](commands|requests)$",
                              "read": "^mb[.]commands$", "write": "^mb[.]requests$"})
        topology()
    finally:
        manage("DELETE", scope)
    print("CONTROL_SETUP_OK")


def topology():
    # AMQPS credentials for the host agent and remote Worker are distinct.
    for user, configure, write, read in [
        ("mb-agent", "^$", "^amq[.]default$", "^mb[.]requests$"),
        ("mb-controller", "^mb[.]reply[.][0-9a-f]{32}$", "^mb[.]commands$", "^mb[.]reply[.][0-9a-f]{32}$"),
    ]:
        if not (CREDENTIALS / user).exists() and manage("GET", "users/" + user) is not None:
            raise RuntimeError("Unexpected existing control user")
        create_secret(user)
        manage("PUT", "users/" + user, {"password": secret(user), "tags": []})
        manage("PUT", f"permissions/{CONTROL}/{user}", {
            "configure": configure, "write": write, "read": read})
    manage("PUT", f"exchanges/{CONTROL}/mb.commands", {"type": "direct", "durable": True})
    manage("PUT", f"queues/{CONTROL}/{REQUEST}", {"durable": True, "arguments": {
        "x-queue-type": "quorum", "x-message-ttl": 30000, "x-max-length": 128,
        "x-max-length-bytes": 131072, "x-overflow": "reject-publish", "x-single-active-consumer": True}})
    manage("POST", f"bindings/{CONTROL}/e/mb.commands/q/{REQUEST}", {"routing_key": "change"})


if __name__ == "__main__":
    install()
