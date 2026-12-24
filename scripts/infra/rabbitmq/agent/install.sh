#!/bin/sh
# Run as root from a directory containing the reviewed agent files.
set -eu
umask 077
cd "$(dirname "$0")"
python3 -c 'import pika,sqlite3'
directory=/opt/sankrav-provisioning
install -d -o root -g root -m 0755 "$directory"
install -m 0644 provision.py setup.py "$directory/"
python3 -B "$directory/setup.py"
cat > /etc/systemd/system/sankrav-provisioning.service <<'UNIT'
[Unit]
Description=Dev RabbitMQ application credential provisioning
After=sankrav-broker.service network-online.target
Wants=sankrav-broker.service
StartLimitIntervalSec=0

[Service]
Type=simple
ExecStart=/usr/bin/python3 -B /opt/sankrav-provisioning/provision.py
Restart=always
RestartSec=10
DynamicUser=true
StateDirectory=sankrav-provisioning
StateDirectoryMode=0700
UMask=0077
LoadCredential=sankrav-provisioner:/srv/sankrav-broker/credentials/sankrav-provisioner
LoadCredential=mb-agent:/srv/sankrav-broker/credentials/mb-agent
LoadCredential=agent-key:/srv/sankrav-broker/credentials/agent-key
NoNewPrivileges=true
CapabilityBoundingSet=
PrivateTmp=true
PrivateDevices=true
ProtectSystem=strict
ProtectHome=true
ProtectKernelTunables=true
ProtectControlGroups=true
ProtectKernelModules=true
RestrictAddressFamilies=AF_INET AF_UNIX
IPAddressDeny=any
IPAddressAllow=localhost
MemoryMax=128M

[Install]
WantedBy=multi-user.target
UNIT
chmod 0644 /etc/systemd/system/sankrav-provisioning.service
systemctl daemon-reload
systemctl enable sankrav-provisioning.service
systemctl restart sankrav-provisioning.service
systemctl is-active sankrav-provisioning
for _ in $(seq 1 30); do
    if python3 -B -c 'from provision import CONTROL, REQUEST, manage; import sys; sys.exit(not manage("GET", f"queues/{CONTROL}/{REQUEST}").get("consumers"))'; then
        echo AGENT_CONSUMER_READY
        exit 0
    fi
    sleep 1
done
echo "Control consumer did not become ready." >&2
exit 1
