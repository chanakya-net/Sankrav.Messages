#!/bin/sh
# Only after verifying signed control-plane provisioning through AMQPS.
set -eu
systemctl is-active --quiet sankrav-provisioning.service
docker port sankrav-broker 15671/tcp | grep -Fx '127.0.0.1:15671' >/dev/null
if test -e /etc/systemd/system/broker-management.socket; then
    systemctl disable --now broker-management.socket
    systemctl stop broker-management.service
    rm -f /etc/systemd/system/broker-management.socket /etc/systemd/system/broker-management.service
    systemctl daemon-reload
fi
test "$(ss -H -lnt 'sport = :15671' | awk '{print $4}')" = '127.0.0.1:15671'
systemctl is-active sankrav-provisioning.service sankrav-broker.service
echo MANAGEMENT_LOOPBACK_ONLY
