#!/usr/bin/env bash
# Disposable TLS fixture. Bind host listeners only to loopback.
set -euo pipefail
cd "$(dirname "$0")/../../../.."
umask 077
lab=$(mktemp -d)
container="messages-agent-check-$$"
agent=scripts/infra/rabbitmq/agent
cleanup() {
  if [[ -n "${pid:-}" ]]; then kill "$pid" 2>/dev/null || true; wait "$pid" || true; fi
  if [[ -n "${created:-}" ]]; then docker rm --force -v "$created" >/dev/null; fi
  rm -rf "$lab"
}
trap cleanup EXIT
mkdir "$lab/tls" "$lab/auth"
openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj /CN=localhost \
  -addext 'subjectAltName=DNS:localhost,IP:127.0.0.1' -keyout "$lab/tls/key.pem" -out "$lab/tls/cert.pem" 2>/dev/null
cat > "$lab/tls/broker.conf" <<'CONFIG'
listeners.tcp = none
listeners.ssl.default = 5671
ssl_options.certfile = /tls/cert.pem
ssl_options.keyfile = /tls/key.pem
ssl_options.verify = verify_none
ssl_options.fail_if_no_peer_cert = false
management.ssl.port = 15671
management.ssl.certfile = /tls/cert.pem
management.ssl.keyfile = /tls/key.pem
management.ssl.verify = verify_none
management.ssl.fail_if_no_peer_cert = false
CONFIG
chmod 755 "$lab/tls"
chmod 644 "$lab/tls/"*
openssl rand -hex 32 > "$lab/auth/sankrav-provisioner"
printf 'RABBITMQ_DEFAULT_USER=sankrav-provisioner\nRABBITMQ_DEFAULT_PASS=%s\n' "$(cat "$lab/auth/sankrav-provisioner")" > "$lab/env"
created=$(docker run -d --user 999:999 --tmpfs /var/lib/rabbitmq:rw,uid=999,gid=999,mode=700 \
  --name "$container" --env-file "$lab/env" -p 127.0.0.1::5671 -p 127.0.0.1::15671 \
  -v "$lab/tls:/tls:ro" -v "$lab/tls/broker.conf:/etc/rabbitmq/conf.d/90-dev.conf:ro" \
  rabbitmq:4.4.2-management@sha256:55a4d0c7057da93a9888eaba861745a673c863b6fd161e2bb01f0de4802c1df5)
uv venv "$lab/venv" --python 3.12
py="$lab/venv/bin/python"
uv pip install --python "$py" pika==1.3.2
for _ in {1..45}; do
  if docker exec "$container" rabbitmq-diagnostics -q check_running >/dev/null 2>&1; then break; fi
  sleep 1
done
docker exec "$container" rabbitmqctl -q add_vhost dev
openssl rand -hex 32 > "$lab/auth/sankrav-worker"
docker exec -i "$container" rabbitmqctl -q add_user sankrav-worker < "$lab/auth/sankrav-worker"
docker exec "$container" rabbitmqctl -q set_permissions -p dev sankrav-worker '.*' '.*' '.*'
export CREDENTIALS_DIRECTORY="$lab/auth" STATE_DIRECTORY="$lab" BROKER_TLS_NAME=localhost PYTHONDONTWRITEBYTECODE=1
AMQP_PORT=$(docker port "$container" 5671/tcp | cut -d: -f2)
MANAGEMENT_PORT=$(docker port "$container" 15671/tcp | cut -d: -f2)
export AMQP_PORT MANAGEMENT_PORT
run_python() { SSL_CERT_FILE="$lab/tls/cert.pem" "$py" "$@"; }
run_python "$agent/test_agent.py"
run_python "$agent/setup.py"
SSL_CERT_FILE="$lab/tls/cert.pem" "$py" "$agent/provision.py" &
pid=$!
sh eng/verify-identity-feed.sh
suite=src/backend/tests/MessageBridge.IntegrationTests
dotnet build "$suite/MessageBridge.IntegrationTests.csproj" -c Release
run_python "$agent/probe.py"
test_client() {
  docker run --rm --network "container:$container" -e MB_AGENT_TEST_UNROUTABLE="$1" -v "$PWD/$suite/bin/Release/net11.0:/suite:ro" \
  -v "$lab/auth:/auth:ro" -v "$lab/tls/cert.pem:/test-ca.crt:ro" -e SSL_CERT_FILE=/test-ca.crt \
  -e DOTNET_ENVIRONMENT=Test -e MB_AGENT_TEST_DIRECTORY=/auth -e MB_AGENT_TEST_PORT=5671 \
  mcr.microsoft.com/dotnet/sdk:11.0 dotnet vstest /suite/MessageBridge.IntegrationTests.dll \
  --TestCaseFilter:FullyQualifiedName~AgentBrokerTests
}
test_client 0
kill "$pid"
wait "$pid"
unset pid
docker exec "$container" rabbitmqctl -q delete_queue -p mb-control-dev mb.requests
test_client 1
