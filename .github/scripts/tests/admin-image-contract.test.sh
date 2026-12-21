#!/usr/bin/env bash
set -euo pipefail

# Exercise the native admin and migration images together, with no network
# access beyond the disposable database's loopback interface.
admin_image="${1:-messagebridge-admin:validation}"
migration_image="messagebridge-migrate:admin-test-$$"
cleanup() {
  if [[ -n "${db:-}" ]]; then docker rm -fv "$db" >/dev/null; fi
  docker image rm "$migration_image" >/dev/null 2>&1 || true
}
trap cleanup EXIT
docker buildx build --load -f src/backend/src/MessageBridge.Worker/Dockerfile.migrate -t "$migration_image" .
POSTGRES_PASSWORD="$(openssl rand -hex 24)"
export POSTGRES_PASSWORD Database__Password="$POSTGRES_PASSWORD"
db=$(docker run -d --network none -e POSTGRES_PASSWORD \
  postgres:17-alpine@sha256:84962f84a57fd2e6333de040999ad81cb6497e10bbf428579955fec06c5db325)
for _ in {1..30}; do
  if docker exec "$db" pg_isready -h 127.0.0.1 -U postgres >/dev/null; then break; fi
  sleep 1
done
opts=(--rm --network "container:$db" --read-only --cap-drop ALL --security-opt no-new-privileges
  --tmpfs "/tmp:rw,nosuid,nodev,mode=1777" --tmpfs "/home/app:rw,nosuid,nodev,uid=1654,gid=1654,mode=0700"
  -e Database__Host=127.0.0.1 -e Database__Port=5432 -e Database__Database=postgres
  -e Database__Username=postgres -e Database__Password -e Database__UseEntraAuth=false)
docker run "${opts[@]}" "$migration_image"
docker run "${opts[@]}" -e Utility__Environment=local -e MessageBridge__WhatsApp__Mode=Simulated "$admin_image" seed
seeded=$(docker exec "$db" psql -U postgres -Atc 'SELECT count(*) > 0 FROM "Revision"')
[[ "$seeded" == t ]]
echo 'Admin image seeded the migrated database with a read-only root filesystem.'
