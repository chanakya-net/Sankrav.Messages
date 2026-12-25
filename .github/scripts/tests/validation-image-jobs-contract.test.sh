#!/usr/bin/env bash
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "$0")/../../.." && pwd)"
WORKFLOW="$REPO_ROOT/.github/workflows/_validation.yml"

fail() {
  printf 'FAIL: %s\n' "$1" >&2
  exit 1
}

job_block() {
  local job="$1"
  awk -v job="$job" '
    $0 == "  " job ":" { found = 1 }
    found && $0 ~ /^  [a-zA-Z0-9_-]+:$/ && $0 != "  " job ":" { exit }
    found { print }
  ' "$WORKFLOW"
}

step_block() {
  local job="$1"
  local step="$2"
  job_block "$job" | awk -v step="$step" '
    $0 == "      - name: " step { found = 1 }
    found && $0 ~ /^      - name:/ && $0 != "      - name: " step { exit }
    found { print }
  '
}

assert_contains() {
  local text="$1"
  local pattern="$2"
  local message="$3"
  printf '%s\n' "$text" | grep -Eq -- "$pattern" || fail "$message"
}

assert_absent() {
  local text="$1"
  local pattern="$2"
  local message="$3"
  if printf '%s\n' "$text" | grep -Eq -- "$pattern"; then
    fail "$message"
  fi
}

assert_existing_jobs_preserved() {
  local job
  for job in format build unit-tests integration-tests buf-checks samples package-generation quality coverage; do
    [ -n "$(job_block "$job")" ] || fail "Existing $job validation job was removed."
  done

  local top_level_permissions
  top_level_permissions="$(sed -n '/^permissions:$/,/^[^[:space:]]/p' "$WORKFLOW")"
  assert_contains "$top_level_permissions" '^  contents: read$' \
    'Validation must retain top-level contents: read permission.'
  assert_absent "$top_level_permissions" 'packages: write' \
    'Validation must not receive package write permission.'

  local integration_block
  integration_block="$(job_block integration-tests)"
  assert_contains "$integration_block" '^      DOTNET_ENVIRONMENT: Test$' \
    'Integration validation must identify its non-production Testcontainers environment.'
  assert_contains "$integration_block" 'uses: docker/setup-qemu-action@[0-9a-f]{40}' \
    'Integration validation must register QEMU for cross-platform migration image tests.'
  assert_contains "$integration_block" 'uses: docker/setup-buildx-action@[0-9a-f]{40}' \
    'Integration validation must configure Buildx for cross-platform migration image tests.'
}

assert_image_job() {
  local job="$1"
  local image="$2"
  local dockerfile="$3"
  local contract_test="$4"
  local block
  block="$(job_block "$job")"

  [ -n "$block" ] || fail "Missing $job validation job."
  assert_contains "$block" 'uses: actions/checkout@[0-9a-f]{40}' \
    "$job must pin actions/checkout to a full commit SHA."
  assert_contains "$block" 'uses: docker/setup-qemu-action@[0-9a-f]{40}' \
    "$job must pin docker/setup-qemu-action to a full commit SHA."
  assert_contains "$block" 'uses: docker/setup-buildx-action@[0-9a-f]{40}' \
    "$job must pin docker/setup-buildx-action to a full commit SHA."
  assert_contains "$block" 'uses: docker/build-push-action@[0-9a-f]{40}' \
    "$job must pin docker/build-push-action to a full commit SHA."
  assert_contains "$block" "file: $dockerfile" \
    "$job must build the expected Dockerfile."
  assert_contains "$block" 'platforms: linux/amd64,linux/arm64' \
    "$job must contract-build amd64 and arm64."
  assert_contains "$block" 'push: false' \
    "$job must explicitly disable pushing."
  assert_contains "$block" "cache-from: type=gha,scope=$image" \
    "$job must read its isolated GHA cache."
  assert_contains "$block" "cache-to: type=gha,mode=max,scope=$image" \
    "$job must write its isolated GHA cache."
  assert_contains "$block" "run: bash .github/scripts/tests/runtime-image-contents.test.sh messagebridge-$image:validation" \
    "$job must check the contents of the scanned runtime image."
  assert_contains "$block" "run: bash .github/scripts/tests/$contract_test" \
    "$job must run the existing runtime image contract."
  assert_contains "$block" 'load: true' "$job must load a local image for scanning."
  assert_contains "$block" "tags: messagebridge-$image:validation" \
    "$job must give the scanned image a deterministic local tag."
  assert_absent "$block" 'push: true' "$job must never push during validation."
  assert_absent "$block" 'packages: write' "$job must not receive package write permission."
}

assert_trivy_policy() {
  local job="$1"
  local image="$2"
  local record block summary upload
  record="$(step_block "$job" "Record $image vulnerabilities")"
  block="$(step_block "$job" "Block fixable $image vulnerabilities")"
  summary="$(step_block "$job" "Summarize $image vulnerabilities")"
  upload="$(step_block "$job" "Upload $image vulnerability report")"

  [ -n "$record" ] || fail "Missing non-blocking $image vulnerability recording step."
  assert_contains "$record" 'uses: aquasecurity/trivy-action@[0-9a-f]{40}' \
    "$image recording scan must pin aquasecurity/trivy-action."
  assert_contains "$record" 'scan-type: image' "$image recording pass must scan an image."
  assert_contains "$record" "image-ref: messagebridge-$image:validation" \
    "$image recording pass must scan the local validation image."
  assert_contains "$record" 'severity: UNKNOWN,LOW,MEDIUM,HIGH,CRITICAL' \
    "$image recording pass must retain findings at every severity."
  assert_contains "$record" 'ignore-unfixed: false' \
    "$image recording pass must include currently unfixed findings."
  assert_contains "$record" "exit-code: [\"']?0[\"']?" \
    "$image recording pass must not block validation."
  assert_contains "$record" "output: artifacts/trivy/$image.txt" \
    "$image recording pass must persist its report."

  [ -n "$block" ] || fail "Missing blocking $image vulnerability scan."
  assert_contains "$block" 'uses: aquasecurity/trivy-action@[0-9a-f]{40}' \
    "$image blocking scan must pin aquasecurity/trivy-action."
  assert_contains "$block" 'severity: HIGH,CRITICAL' \
    "$image blocking scan must select HIGH and CRITICAL findings."
  assert_contains "$block" 'ignore-unfixed: true' \
    "$image blocking scan must exempt currently unfixed findings."
  assert_contains "$block" "exit-code: [\"']?1[\"']?" \
    "$image blocking scan must fail on selected fixable findings."

  [ -n "$summary" ] || fail "Missing $image vulnerability summary step."
  assert_contains "$summary" 'if: always\(\)' "$image summary must run after a blocking result."
  assert_contains "$summary" 'GITHUB_STEP_SUMMARY' "$image findings must reach the step summary."
  assert_contains "$summary" "artifacts/trivy/$image.txt" \
    "$image summary must use the recorded report."

  [ -n "$upload" ] || fail "Missing $image vulnerability report upload."
  assert_contains "$upload" 'if: always\(\)' "$image report upload must survive scan failure."
  assert_contains "$upload" 'uses: actions/upload-artifact@[0-9a-f]{40}' \
    "$image report upload must pin actions/upload-artifact."
  assert_contains "$upload" "path: artifacts/trivy/$image.txt" \
    "$image report upload must use the recorded report."
}

assert_workflow_contract_job() {
  local block
  block="$(job_block workflow-contracts)"
  [ -n "$block" ] || fail 'Missing docker-free workflow-contracts validation job.'
  assert_contains "$block" 'uses: actions/checkout@[0-9a-f]{40}' \
    'Workflow contract job must pin actions/checkout.'
  local test
  for test in validation-image-jobs-contract trivy-policy; do
    assert_contains "$block" "bash .github/scripts/tests/$test\\.test\\.sh" \
      "Workflow contract job must run $test.test.sh."
  done
  assert_absent "$block" 'docker/setup-|docker/build-|docker run|packages: write' \
    'Workflow contract job must stay docker-free and read-only.'
}

assert_dev_federation_probe() {
  local file="$1" probe triggers
  probe="$(cat "$file")"
  triggers="$(sed -n '/^on:$/,/^permissions:/p' "$file" | sed '/^$/d')"
  [ "$triggers" = $'on:\n  workflow_dispatch:\npermissions: {}' ] ||
    fail 'The Dev federation probe must be manual with no default permissions.'
  grep -Fxq "    if: github.ref == 'refs/heads/main' && github.repository_id == '1290173233'" "$file" ||
    fail 'The Dev federation probe must be restricted to main in the original repository.'
  grep -Fxq '    environment: ${{ matrix.environment }}' "$file" ||
    fail 'The Dev federation probe must use protected environments.'
  [ "$(grep -E '^[[:space:]]+[^:]+: write' "$file")" = '      id-token: write' ] ||
    fail 'Only the Dev probe job may request an OIDC token.'
  [ "$(grep -Ec '^[[:space:]]+(- )?uses:' "$file")" = 1 ] ||
    fail 'The Dev probe should only use Azure Login.'
  assert_contains "$probe" '^        uses: azure/login@[0-9a-f]{40}([[:space:]]|$)' \
    'The Dev probe must pin Azure Login.'
  assert_contains "$probe" 'az storage blob list .*--auth-mode login' \
    'The Dev probe must check workload state access using Entra.'
  assert_absent "$probe" 'push: true|docker (login|push)|nuget push|tofu apply|az .* (create|delete|update|upload|set) ' \
    'The Dev federation probe must not publish or deploy.'
}

assert_dev_deployment() {
  local deploy="$REPO_ROOT/.github/workflows/deploy-dev.yml"
  local infra="$REPO_ROOT/.github/workflows/_infrastructure-dev.yml"
  local file WORKFLOW
  for file in "$deploy" "$infra"; do
    grep -Fxq 'permissions: {}' "$file" || fail "Deployment workflows must start without permissions: $file"
    if grep -E '^[[:space:]]+(- )?uses: ' "$file" | grep -Ev 'uses: (\./|[^@]+@[0-9a-f]{40}([[:space:]]|$))' >/dev/null; then
      fail "Deployment workflows must pin every action by commit: $file"
    fi
  done
  grep -Fq "github.ref == 'refs/heads/main' && github.repository_id == '1290173233'" "$deploy" ||
    fail 'Deployment must be restricted to main in the original repository.'

  WORKFLOW="$infra"
  [ "$(grep -Ec '^  [a-z-]+:$' <(sed -n '/^jobs:$/,$p' "$infra"))" = 2 ] ||
    fail 'Infrastructure must have exactly a preview job and an approval job.'
  assert_contains "$(job_block plan)" '^    environment: \$\{\{ inputs\.plan-environment \}\}$' \
    'The infrastructure preview must use the read-only environment.'
  assert_absent "$(job_block plan)" 'pipeline\.py (apply|release)' 'The infrastructure preview must not change Azure.'
  assert_contains "$(job_block apply)" '^    environment: \$\{\{ inputs\.apply-environment \}\}$' \
    'Infrastructure changes must wait for approval.'
  assert_contains "$(job_block apply)" 'pipeline\.py apply "\$TARGET" "\$REVIEWED"' \
    'Only the reviewed infrastructure change may be applied.'

  WORKFLOW="$deploy"
  assert_contains "$(job_block infrastructure-rabbitmq)" '^      apply-environment: dev-rabbitmq$' \
    'RabbitMQ changes must use their approval environment.'
  assert_contains "$(job_block infrastructure-messages)" '^      apply-environment: dev-messaging-infra$' \
    'Messages infrastructure must use its approval environment.'
  assert_contains "$(job_block application)" '^      name: dev-messaging$' 'The application release must wait for approval.'
  assert_contains "$(job_block application)" "needs\\.infrastructure-messages\\.result == 'success'" \
    'The application release must follow infrastructure.'
  assert_contains "$(job_block application)" '^      group: dev-change-messaging$' \
    'The application release must not overlap an infrastructure change.'
  assert_contains "$(WORKFLOW="$infra" job_block apply)" '^      group: dev-change-\$\{\{ inputs\.target \}\}$' \
    'Infrastructure changes must not overlap an application release.'
  for file in prepare release; do
    assert_absent "$(job_block "$file")" 'id-token: write|azure/login' "The $file job must not reach Azure."
  done
}

assert_main_build() {
  local WORKFLOW="$REPO_ROOT/.github/workflows/build.yml" job
  [ "$(sed -n '/^on:$/,/^permissions:/p' "$WORKFLOW" | sed '/^$/d')" = \
    $'on:\n  push:\n    branches:\n      - main\npermissions:' ] || fail 'Images must come only from pushes to main.'
  assert_contains "$(job_block images)" '^    needs: \[validate, services\]$' 'Images must wait for the validation.'
  assert_contains "$(job_block images)" "exit-code: [\"']?1[\"']?" 'Images with fixable vulnerabilities must not be published.'
  [ "$(grep -Ec '^[^#]*: write$' "$WORKFLOW")" = 1 ] || fail 'Only the image job may write, and only packages.'
  assert_contains "$(job_block images)" '^      packages: write$' 'The image job must publish the images.'
  for job in validate services images digests; do
    assert_absent "$(job_block "$job")" 'environment:|azure/login' "The $job job must not deploy."
  done
}

assert_cluster_release() {
  local WORKFLOW="$REPO_ROOT/.github/workflows/release-k3s.yml"
  assert_contains "$(job_block prepare)" "github\\.ref == 'refs/heads/main'" 'A cluster release must start from main.'
  assert_contains "$(job_block prepare)" 'required_reviewers' 'A cluster release must confirm its approval gate.'
  assert_absent "$(job_block prepare)" ': write' 'Preparing a cluster release must stay read-only.'
  assert_contains "$(job_block release)" \
    "^    environment: \\$\\{\\{ endsWith\\(inputs\\.change, '-rabbitmq'\\) && 'dev-k3s-broker' \\|\\| 'dev-k3s' \\}\\}$" \
    'A cluster release must wait for approval, and RabbitMQ for its own.'
  assert_absent "$(job_block release)" 'azure/login|packages: write' 'A cluster release must not reach Azure or publish images.'
}

[ -f "$WORKFLOW" ] || fail "Missing validation workflow: $WORKFLOW"
assert_dev_deployment
assert_main_build
assert_cluster_release
assert_dev_federation_probe "$REPO_ROOT/.github/workflows/verify-dev-federation.yml"
for workflow in "$REPO_ROOT"/.github/workflows/*.{yml,yaml}; do
  [ -f "$workflow" ] || continue
  case "${workflow##*/}" in
    _validation.yml|pr-validation.yml) ;;
    build.yml|release-k3s.yml|verify-dev-federation.yml|deploy-dev.yml|_infrastructure-dev.yml) continue ;; # Checked above.
    *) fail "Unexpected workflow in build-only CI: $workflow" ;;
  esac
  if grep -Eq '^[[:space:]]*(environment:|push: true|[^:]+: write$)|azure/login|docker/login-action|dotnet nuget push' "$workflow"; then
    fail "Build-only workflow contains release permissions or deployment steps: $workflow"
  fi
done
assert_existing_jobs_preserved
assert_image_job worker-image worker src/backend/src/MessageBridge.Worker/Dockerfile \
  worker-image-contract.test.sh
assert_image_job migration-image migrate src/backend/src/MessageBridge.Worker/Dockerfile.migrate \
  migration-image-contract.test.sh
assert_image_job admin-image admin src/backend/src/MessageBridge.Admin/Dockerfile \
  admin-image-contract.test.sh
assert_trivy_policy admin-image admin
assert_trivy_policy worker-image worker
assert_trivy_policy migration-image migrate
assert_workflow_contract_job

printf '%s\n' 'Validation image jobs contract checks passed.'
