#!/bin/sh
set -eu
umask 077
cd /local
if ! openssl x509 -in localhost.crt -checkend 86400 -noout >/dev/null 2>&1 || [ ! -s localhost.key ]; then
  openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -noenc -days 365 \
    -subj '/CN=localhost' -addext 'subjectAltName=DNS:localhost,IP:127.0.0.1' \
    -keyout localhost.key -out localhost.crt
fi
mkdir -p keys
cd /app
dotnet MessageBridge.Admin.dll "${1:-local-bootstrap}"
exec dotnet MessageBridge.Admin.dll
