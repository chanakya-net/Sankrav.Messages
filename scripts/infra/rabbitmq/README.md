# Dev RabbitMQ operations

The broker runs on `vm-rabbitmq-dev` in `Sankrav-dev-RabbitMQ` under Visual Studio
Professional. Its OpenTofu root is `.tofu/envs/dev/rabbitmq`. The backend uses
`workload/dev.tfstate` in the broker account. The power runbooks and IAM require
an operator authorized to manage these resources. The GitHub workload role
intentionally has fewer permissions.

## Inspect a deployment

From the repository root, run `scripts/infra/rabbitmq/plan.sh` with both
Azure CLI sessions available. The command reads Retail and Garage API outbound
addresses in POC Deployments. Review any egress changes and retain both sets.
Set `BROKER_SSH_PUBLIC_KEY` to the original public key path if different from
`~/.ssh/id_ed25519.pub`. The plan returns 0 for no changes and 2 for changes.
A VM replacement is blocked to protect local RabbitMQ data. Check backup and
restore before any intentional replacement.

## Network and credentials

- The DNS-only A record `rabbitmq-dev.sankrav.com` must match the static IPv4
  on `pip-rabbitmq-dev`. Remove the DNS record before releasing that address.
- Port 5671 accepts TLS from allowlisted application egress addresses.
  Cloud egress IPs can be shared. Authenticate every publisher independently.
  Port 80 serves only ACME HTTP-01 validation during issuance or renewal.
  The VM denies other inbound traffic. Use Azure VM Run Command for maintenance.
- Docker binds management HTTPS to host loopback only. External apps use
  AMQPS on port 5671. Do not expose the management API, including to the Worker.
- The dedicated Worker identity reads only its three broker references from
  the Messaging vault. Host credentials under `/srv/sankrav-broker/credentials`
  require root access. Never print them, copy them into state or distribute
  them to publishers. Keep the administrator credential solely on the host.
- The broker uses RabbitMQ 4.4.2 with Erlang inside a digest-pinned official
  Docker image. Configure the Worker with
  `MessageBridge__TransportRetry__UseQuorumRedelivery=true` for native delays.

## Onboarding with default Azure networking

The data vhost is `dev`. The separate `mb-control-dev` vhost accepts
provisioning commands only from `mb-controller`. The controller has no
management permissions. Set `Utility__Environment=dev`,
`MessageBridge__Topology__EnvironmentPrefix=dev` and
`RabbitMq__VirtualHost=dev`. Reference these Key Vault secrets from the Worker.

| Setting | Secret |
| --- | --- |
| `RabbitMq__ConnectionString` | `rabbitmq-connection-string` |
| `Applications__AgentUri` | `rabbitmq-agent-uri` |
| `Applications__AgentKey` | `rabbitmq-agent-key` |

Omit direct HTTP management credentials. Each request includes the desired
operation, unique nonce, UTC time, application ID, generated username and
password hash for creation. Worker waits for a signature bound to the exact
request. A timeout or rejection leaves the operation pending for reconciliation.
The broker agent records nonces and immutable user bindings in SQLite under
`/var/lib/sankrav-provisioning`. Retired usernames cannot be reissued. Preserve
this registry with the RabbitMQ volume. Rotate the controller password and
shared signing key in a coordinated maintenance window. Generate a replacement
application user through Admin when rotating a publisher credential.

On the VM, run `agent/install.sh` as root from the reviewed script directory
after RabbitMQ starts. It manages the dedicated control vhost and starts
`sankrav-provisioning` as a systemd dynamic user with limited credential files.
Run `python3 -B agent/probe.py` as root for an isolated synthetic route, including
a negative read test and retirement. The disposable local TLS suite runs
with `scripts/infra/rabbitmq/agent/test-local.sh` from the repository root
using Docker, uv, OpenSSL and the pinned .NET SDK. It removes its own containers.
Check actual Worker egress IPs before release. Default networking must have
no custom subnet, cross-tenant peering or private DNS override.

## Installation and recovery

The scripts in this directory run as root on the dedicated Ubuntu VM.
`prepare.sh` installs Docker, Certbot and the test client, pulls the pinned
image and obtains a certificate. Run it only after confirming DNS and port 80.
`install.sh` installs the renewal hook and systemd service, provisions accounts
and removes the guest user. Running it again restarts the broker.
Check the explicit success markers and stderr because a successful Azure
Run Command operation alone does not prove script completion.

RabbitMQ data persists under `/srv/sankrav-broker/data` on the managed OS disk.
The single node supports restart recovery. It has no replica or independent
backup. Preserve the stable node hostname and volume across container updates.

The daily automation account `aa-rabbitmq-power-dev` deallocates the VM at
02:00 IST and starts it at 06:20 IST for a 06:30 availability target. It has
power and status permissions on this VM alone. A completed runbook verifies
the Azure power state. Use `python3 check.py health` on the VM to verify
TLS and authentication separately. Certbot renews with its system timer and
a deployment hook reloads the TLS files.

During an approved downtime test, run `python3 check.py prepare`, check for
`PROBE_OK`, then run `stop-rabbitmq-dev` and wait for deallocation. Start
`start-rabbitmq-dev` and wait for completion. Run `python3 check.py verify`
to consume the saved synthetic message and remove the probe. Investigate
failed probes before retrying. Never purge existing queues for this test.
