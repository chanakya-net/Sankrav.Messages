#!/usr/bin/env sh
set -eu
cd "$(dirname "$0")/identity-feed"
test "$(find . -mindepth 1 -maxdepth 1 | wc -l)" -eq 4
test "$(wc -l < SHA256SUMS)" -eq 3
for id in Contracts Client AspNetCore; do
  artifact="Sankrav.Identity.$id.1.1.0-preview.10.nupkg"
  test -f "$artifact" && test ! -L "$artifact" || exit 1
  test "$(cut -c 67- SHA256SUMS | grep -Fxc "$artifact")" -eq 1
done
if command -v sha256sum >/dev/null; then
  sha256sum --strict -c SHA256SUMS
else
  shasum -a 256 -c SHA256SUMS
fi
