#!/usr/bin/env bash
set -euo pipefail

# Inspect the actual runtime filesystem without needing a shell inside it.
image="${1:?Supply the loaded runtime image}"
user=$(docker image inspect --format '{{.Config.User}}' "$image")
[[ "$user" == 1654 ]] || { echo "Unexpected runtime user on $image: $user" >&2; exit 1; }
files=$(mktemp)
container=$(docker create "$image")
trap 'docker rm "$container" >/dev/null; rm -f "$files"' EXIT
docker export "$container" | tar -tf - >"$files"

for required in etc/os-release lib/apk/db/installed etc/ssl/certs/ca-certificates.crt usr/lib/libgssapi_krb5.so.2; do
  grep -Fxq "$required" "$files" || { echo "$image lacks $required" >&2; exit 1; }
done
if grep -E '^((usr/)?s?bin/[^/]+$|usr/share/dotnet/sdk/|.*/createdump$|app/runtimes/win)' "$files" | grep -Fvx usr/bin/dotnet; then
  echo "$image contains unexpected tools or platform assets" >&2
  exit 1
fi
if grep -Fxq app/migrate "$files"; then
  if grep -q '^usr/share/dotnet/' "$files"; then
    echo 'The self-contained migration bundle must not include a second runtime.' >&2
    exit 1
  fi
else
  grep -Fxq usr/bin/dotnet "$files"
fi
echo "$image runtime contents passed."
