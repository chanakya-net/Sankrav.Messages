#!/usr/bin/env sh
set -eu
cd "$(dirname "$0")"
# The SDK container sees only the materialized feed, never the CI token.
if [ "${1:-}" != "--offline" ]; then
  python3 bootstrap-packages.py
fi
cd identity-feed
test "$(find . -mindepth 1 -maxdepth 1 | wc -l)" -eq 4
test "$(wc -l < SHA256SUMS)" -eq 3
version=$(sed -nE 's/^[a-f0-9]{64}  Sankrav\.Identity\.Contracts\.([0-9]+\.[0-9]+\.[0-9]+)\.nupkg$/\1/p' SHA256SUMS)
test -n "$version"
for id in Contracts Client AspNetCore; do
  artifact="Sankrav.Identity.$id.$version.nupkg"
  test -f "$artifact" && test ! -L "$artifact" || exit 1
  test "$(cut -c 67- SHA256SUMS | grep -Fxc "$artifact")" -eq 1
  grep -Fq "Include=\"Sankrav.Identity.$id\" Version=\"[$version]\"" ../../src/backend/Directory.Packages.props
done
if command -v sha256sum >/dev/null; then
  sha256sum --strict -c SHA256SUMS
else
  shasum -a 256 -c SHA256SUMS
fi
