# RabbitMQ accounts in Dev

Follow [cluster operations](../../../deploy/k3s/README.md) for maintenance and recovery.

## Access

Obtain platform approval for AMQPS on 5671 and authenticate each publisher independently.
Keep management inside the pod. Never give Worker HTTP management credentials.
Use the restricted [viewer permissions](../../../deploy/k3s/README.md#commands-for-the-owner).

## The agent

Keep provisioning isolated from message traffic. Reconcile timeouts or rejected requests before retrying.
Preserve `agent/registry.sqlite3` with broker data so removed accounts cannot return. Never reuse retired
usernames. Rotate the controller password and shared signing key together in a maintenance window.
For publisher rotation generate a replacement application user through Admin.

## Files and tests

Run the TLS test from the repository root with `scripts/infra/rabbitmq/agent/test-local.sh`.
Install Docker, uv, OpenSSL and the pinned .NET SDK first.
For export checks install `pika` and run `python3 -B -m unittest test_backup` inside `agent`.
