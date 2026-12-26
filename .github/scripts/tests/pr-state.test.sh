#!/usr/bin/env bash
set -euo pipefail

repo=$(cd "$(dirname "$0")/../../.." && pwd)
fixture=$(mktemp -d)
trap 'rm -rf "$fixture"' EXIT
mkdir -p "$fixture/.github/"{scripts,workflows} "$fixture/.tofu/bootstrap"
cp "$repo/.github/scripts/check-pr-state.rb" "$fixture/.github/scripts/"
cd "$fixture"

check() {
  ruby .github/scripts/check-pr-state.rb
}

reject() {
  if check 2>failure; then
    echo "Expected rejection of $1" >&2
    exit 1
  fi
  grep -F "$1" failure >/dev/null || { cat failure >&2; exit 1; }
}

cat >.github/workflows/pr.yml <<'YAML'
on: pull_request
permissions:
  contents: read
jobs:
  validate:
    uses: ./.github/workflows/checks.yml
YAML

cat >.github/workflows/checks.yml <<'YAML'
on: workflow_call
jobs:
  checks:
    runs-on: ubuntu-latest
    steps:
      - run: tofu init -backend=false
YAML
check

echo 'subject = "repo:example/messages:pull_request"' >.tofu/bootstrap/identities.tf
reject '.tofu/bootstrap/identities.tf'
echo 'subject = "repo:example/messages:environment:dev-messaging-plan"' >.tofu/bootstrap/identities.tf
check

printf '    permissions:\n      id-token: write\n' >>.github/workflows/checks.yml
reject '.github/workflows/checks.yml / checks'

cat >.github/workflows/checks.yml <<'YAML'
on: workflow_call
jobs:
  checks:
    runs-on: ubuntu-latest
    steps:
      - run: |
          tofu init \
            -backend=false
YAML
check
cp .github/workflows/checks.yml offline
for command in 'az login' 'az storage blob list' 'tofu refresh' 'terraform import' 'tofu workspace list' \
               'echo ${{ toJSON(secrets) }}' 'ARM_ACCESS_KEY=${{ secrets.STATE_KEY }}'; do
  cp offline .github/workflows/checks.yml
  printf '          %s\n' "$command" >>.github/workflows/checks.yml
  reject '.github/workflows/checks.yml / checks'
done
