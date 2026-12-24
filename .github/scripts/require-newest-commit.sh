#!/usr/bin/env bash
# Stop unless COMMIT is the newest main commit that passed Main Validation.
set -euo pipefail

newest="$(gh api "repos/$GITHUB_REPOSITORY/actions/workflows/main-validation.yml/runs?branch=main&event=push&status=success&per_page=1" \
  --jq '.workflow_runs[0].head_sha')"
if [[ "$newest" != "$COMMIT" ]]; then
  echo "::error::$COMMIT is not the newest validated main commit. Approve the run for $newest instead."
  exit 1
fi
