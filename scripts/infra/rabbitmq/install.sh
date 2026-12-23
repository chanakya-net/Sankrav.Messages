#!/bin/sh
# Runs as root on the dedicated Ubuntu broker after prepare.sh.
set -eu
umask 077
name=rabbitmq-dev.sankrav.com
image=rabbitmq:4.4.2-management@sha256:55a4d0c7057da93a9888eaba861745a673c863b6fd161e2bb01f0de4802c1df5
base=/srv/sankrav-broker
openssl x509 -in "/etc/letsencrypt/live/$name/fullchain.pem" -checkend 86400 -noout
docker image inspect "$image" >/dev/null
install -d -m 0750 "$base" "$base/tls"
install -d -m 0700 "$base/credentials"
install -d -o 999 -g 999 -m 0700 "$base/data"
cat > /etc/letsencrypt/renewal-hooks/deploy/rabbitmq <<'HOOK'
#!/bin/sh
set -eu
dir=/srv/sankrav-broker/tls
cert=/etc/letsencrypt/live/rabbitmq-dev.sankrav.com
test "${RENEWED_LINEAGE:-$cert}" = "$cert" || exit 0
for f in fullchain privkey; do
  install -o 999 -g 999 -m 0400 "$cert/$f.pem" "$dir/$f.pem.next"
  mv -f "$dir/$f.pem.next" "$dir/$f.pem"
done
if systemctl is-active --quiet sankrav-broker; then
  docker exec sankrav-broker rabbitmqctl eval 'ssl:clear_pem_cache().'
fi
HOOK
chmod 0700 /etc/letsencrypt/renewal-hooks/deploy/rabbitmq
chown 999:999 "$base/tls"
/etc/letsencrypt/renewal-hooks/deploy/rabbitmq
cat > "$base/rabbitmq.conf" <<'CONF'
listeners.tcp = none
listeners.ssl.default = 5671
ssl_options.certfile = /broker-tls/fullchain.pem
ssl_options.keyfile = /broker-tls/privkey.pem
ssl_options.verify = verify_none
ssl_options.fail_if_no_peer_cert = false
ssl_options.versions.1 = tlsv1.3
ssl_options.versions.2 = tlsv1.2
management.tcp.ip = 127.0.0.1
management.ssl.port = 15671
management.ssl.certfile = /broker-tls/fullchain.pem
management.ssl.keyfile = /broker-tls/privkey.pem
management.ssl.verify = verify_none
management.ssl.fail_if_no_peer_cert = false
disk_free_limit.absolute = 2GB
vm_memory_high_watermark.absolute = 1800MB
CONF
chmod 0644 "$base/rabbitmq.conf"
cat > /etc/systemd/system/sankrav-broker.service <<UNIT
[Unit]
Description=Sankrav Dev RabbitMQ
After=network-online.target docker.service
Requires=docker.service
PartOf=docker.service
Wants=network-online.target

[Service]
Restart=always
RestartSec=8
TimeoutStopSec=100
ExecStartPre=-/usr/bin/docker rm -f sankrav-broker
ExecStart=/usr/bin/docker run --name sankrav-broker --hostname rabbitmq-dev --pull=never --log-opt max-size=10m --log-opt max-file=3 --ulimit nofile=65536:65536 -p 5671:5671 -p 127.0.0.1:15671:15671 -v $base/data:/var/lib/rabbitmq -v $base/rabbitmq.conf:/etc/rabbitmq/conf.d/90-sankrav.conf:ro -v $base/tls:/broker-tls:ro $image
ExecStop=/usr/bin/docker stop -t 80 sankrav-broker
[Install]
WantedBy=multi-user.target
UNIT
chmod 0644 /etc/systemd/system/sankrav-broker.service
systemctl daemon-reload
systemctl enable sankrav-broker
systemctl restart sankrav-broker
ctl() { docker exec sankrav-broker rabbitmqctl -q "$@"; }
for _ in $(seq 1 45); do
  if docker exec sankrav-broker rabbitmq-diagnostics -q check_running >/dev/null 2>&1; then break; fi
  sleep 2
done
docker exec sankrav-broker rabbitmq-diagnostics -q check_running
if ! ctl list_vhosts name | grep -qx dev; then ctl add_vhost dev; fi
if ctl list_users | grep -q '^guest[[:space:]]'; then ctl delete_user guest; fi
for user in sankrav-worker sankrav-provisioner; do
  password=$base/credentials/$user
  if ! ctl list_users | grep -q "^${user}[[:space:]]"; then
    if ! test -s "$password"; then openssl rand -hex 32 > "$password"; fi
    docker exec -i sankrav-broker rabbitmqctl -q add_user "$user" < "$password"
  fi
  test -s "$password"
done
ctl set_permissions -p dev sankrav-worker '.*' '.*' '.*'
ctl set_user_tags sankrav-provisioner administrator
ctl set_permissions -p dev sankrav-provisioner '^$' '^$' '^$'
ctl list_users
docker exec sankrav-broker rabbitmq-diagnostics -q listeners
echo INSTALL_OK
