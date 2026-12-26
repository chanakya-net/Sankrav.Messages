# RabbitMQ accounts in Dev

RabbitMQ runs on the cluster in the namespace `broker`. Its settings are in
`deploy/k3s/rabbitmq.yaml`. [The guide](../../../deploy/k3s/README.md) describes how to
start, stop, check and restore it. This folder holds the agent that creates and
removes the accounts of the products, and the daily export.

## Access

- Applications use AMQPS on port 5671. The platform decides which products may
  reach it. Authenticate every publisher independently.
- The management API and RabbitMQ's page answer only inside the pod. Do not
  expose them, including to the Worker.
- Worker reads its three references from the Messaging vault. The agent and the
  administrator get new passwords with every pod, and nothing stores them.
- RabbitMQ 4.4.2 runs from a digest-pinned official image. Configure the Worker
  with `MessageBridge__TransportRetry__UseQuorumRedelivery=true` for native
  delays.

## The agent

The data vhost is `dev`. The separate `mb-control-dev` vhost accepts provisioning
commands only from `mb-controller`. The controller has no management permissions.
Set `Utility__Environment=dev`, `MessageBridge__Topology__EnvironmentPrefix=dev`
and `RabbitMq__VirtualHost=dev`. The Worker gets these Key Vault secrets:

| Setting | Secret |
| --- | --- |
| `RabbitMq__ConnectionString` | `rabbitmq-connection-string` |
| `Applications__AgentUri` | `rabbitmq-agent-uri` |
| `Applications__AgentKey` | `rabbitmq-agent-key` |

Omit direct HTTP management credentials. Each request includes the desired
operation, unique nonce, UTC time, application ID, generated username and
password hash for creation. Worker waits for a signature bound to the exact
request. A timeout or rejection leaves the operation pending for reconciliation.

The agent records nonces and immutable user bindings in the SQLite ledger
`agent/registry.sqlite3` in RabbitMQ's folder. Retired usernames cannot be
reissued. Preserve this ledger with RabbitMQ's data. Rotate the controller
password and shared signing key in a coordinated maintenance window. Generate a
replacement application user through Admin when rotating a publisher credential.

## Files and tests

`agent/Dockerfile` packs `provision.py` (the agent), `ledger.py` (its check before
every start) and `backup.py` (the daily export). `build.yml` publishes the image
as `sankrav.messages/agent`.

`setup.py` and `probe.py` belong to the local test. Run it from the repository
root with `scripts/infra/rabbitmq/agent/test-local.sh`. It uses Docker, uv,
OpenSSL and the pinned .NET SDK, starts RabbitMQ with TLS on loopback, and
removes its own containers. The test of the export runs in CI:
`python3 -B -m unittest test_backup` in `agent`, with `pika` installed.
