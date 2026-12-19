#!/usr/bin/env bash
# Validate the resolved stack without starting containers or loading any developer credentials.
set -euo pipefail
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT
mkdir "$scratch/eng"
cp eng/configure-metatest.sh "$scratch/eng"
cp docker-compose{,.metatest}.yml "$scratch/"
cd "$scratch"
if docker compose -f docker-compose.metatest.yml config --quiet 2>/dev/null; then
  echo 'Missing MetaTest credentials must fail closed.' >&2
  exit 1
fi
printf '%s\n' 111111 222222 222222 +12025550123 '' synthetic-test-placeholder-not-a-real-token | bash eng/configure-metatest.sh
if bash eng/configure-metatest.sh </dev/null 2>/dev/null; then exit 1; fi
docker compose --env-file .env.metatest -f docker-compose.metatest.yml config --format json | jq -e '
  .name == "messagebridge-metatest" and
  (.services.postgres.ports // [] | length) == 0 and
  (.services.rabbitmq.ports // [] | length) == 0 and
  .services.admin.command == ["metatest-bootstrap"] and
  .services.admin.environment.Utility__ProviderWrites == "false" and
  .services.admin.environment.Admin__TestMessages == "true" and
  .services.admin.ports[0].published == "5188" and
  .services.worker.ports[0].published == "5281" and
  ([.services.admin, .services.worker] | all(
    (.ports | length) == 1 and .ports[0].host_ip == "127.0.0.1" and
    .environment.MessageBridge__WhatsApp__Mode == "MetaTest" and
    .environment.MessageBridge__Topology__EnvironmentPrefix == "metatest" and
    .environment.Database__Database == "messagebridge_metatest" and
    .environment.MB_META_DIGEST != .environment.MB_META_ROUTE
  ))' >/dev/null
