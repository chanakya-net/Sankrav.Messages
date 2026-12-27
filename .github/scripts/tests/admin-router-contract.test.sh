#!/usr/bin/env bash
set -euo pipefail

# Runs the router of deploy/k3s/admin.yaml in front of a stand-in for Admin. Visitors must not reach the readiness check, because it asks
# the database, but the probe of Kubernetes must.
cd "$(dirname "$0")/../../.."
work=$(mktemp -d)
router="" admin=""
cleanup() {
  if [[ -n $admin ]]; then docker rm -f "$admin" > /dev/null; fi
  if [[ -n $router ]]; then docker rm -f "$router" > /dev/null; fi
  rm -rf "$work"
}
trap cleanup EXIT

ruby -ryaml -rjson - deploy/k3s/admin.yaml "$work" << 'EOF'
source, folder = ARGV
router = YAML.load_file(source).dig("spec", "template", "spec", "containers").find { |c| c["name"] == "router" }
File.write("#{folder}/router.sh", router["args"].fetch(0))
File.write("#{folder}/image", router["image"])
File.write("#{folder}/probe.json", JSON.generate(router.dig("readinessProbe", "httpGet")))
EOF
image=$(< "$work/image")
probe_port=$(jq -er .port "$work/probe.json")
probe_path=$(jq -er .path "$work/probe.json")
probe_host=$(jq -er '.httpHeaders[] | select(.name == "Host") | .value' "$work/probe.json")
[[ $probe_port != 8080 ]] || { echo "The probe uses the port of the visitors." >&2; exit 1; }

openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj /CN=localhost -addext subjectAltName=DNS:localhost \
  -keyout "$work/local-tls-key" -out "$work/local-tls-cert" 2> /dev/null
cat > "$work/admin.conf" << 'EOF'
pid /tmp/admin.pid;
events {}
http {
  access_log off;
  client_body_temp_path /tmp/a; proxy_temp_path /tmp/b; fastcgi_temp_path /tmp/c; scgi_temp_path /tmp/d; uwsgi_temp_path /tmp/e;
  ssl_certificate /trust/local-tls-cert;
  ssl_certificate_key /trust/local-tls-key;
  # Anything unexpected answers 500, so that it never looks like a 404 of the router.
  server {
    listen 127.0.0.1:8443 ssl default_server;
    return 500;
  }
  server {
    listen 127.0.0.1:8443 ssl;
    server_name messages.sankrav.com;
    location = /health/ready {
      if (-f /trust/database-is-down) { return 503; }
      return 200;
    }
    location = /sign-in { return 200; }
    location / { return 500; }
  }
}
EOF
# mktemp makes a folder that only its owner can read, and the image runs as another user.
chmod 755 "$work"
chmod 644 "$work"/*

router=$(docker run -d -p 127.0.0.1::8080 -p "127.0.0.1::$probe_port" -v "$work:/trust:ro" "$image" sh -e /trust/router.sh)
admin=$(docker run -d --network "container:$router" -v "$work:/trust:ro" "$image" nginx -c /trust/admin.conf -g 'daemon off;')
public=$(docker port "$router" 8080/tcp)
private=$(docker port "$router" "$probe_port/tcp")

ask() {
  curl -sS --path-as-is --max-time 5 --output /dev/null --write-out '%{http_code}' --header "Host: $2" "http://$1$3"
}
expect() {
  local status
  status=$(ask "${@:2}")
  [[ $status == "$1" ]] || { echo "$3 $4 on $2 answered $status instead of $1." >&2; exit 1; }
}

for _ in {1..30}; do
  if [[ $(ask "$private" "$probe_host" "$probe_path" 2> /dev/null) == 200 ]]; then break; fi
  sleep 1
done
expect 200 "$private" "$probe_host" "$probe_path"
touch "$work/database-is-down"
expect 503 "$private" "$probe_host" "$probe_path"
rm "$work/database-is-down"
expect 500 "$private" other.example "$probe_path" # The stand-in refuses a wrong Host, as Admin does.
expect 404 "$private" "$probe_host" /
expect 404 "$private" "$probe_host" /sign-in

expect 200 "$public" messages.sankrav.com /sign-in
for path in /health/ready /health/ready/ '/health/ready?x=1' /HEALTH/Ready //health//ready /x/../health/ready /%68ealth/ready /health%2Fready \
  /health /internal/identity/events; do
  expect 404 "$public" messages.sankrav.com "$path"
done
expect 404 "$public" messages-receiver.sankrav.com /health/ready
expect 404 "$public" unknown.example /health/ready
echo 'Only the private port of the router answers the readiness check.'
