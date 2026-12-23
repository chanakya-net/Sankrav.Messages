#!/bin/sh
set -eu
umask 077
cloud-init status --wait || test "$?" = 2
export DEBIAN_FRONTEND=noninteractive
apt-get -o DPkg::Lock::Timeout=300 -o Acquire::Retries=3 update -qq
apt-get -o DPkg::Lock::Timeout=300 -o Acquire::Retries=3 install -y -qq --no-install-recommends docker.io certbot python3-pika ca-certificates curl >/dev/null
systemctl enable --now docker certbot.timer
docker pull rabbitmq:4.4.2-management@sha256:55a4d0c7057da93a9888eaba861745a673c863b6fd161e2bb01f0de4802c1df5
host=rabbitmq-dev.sankrav.com
expected=$(curl -fsS -H Metadata:true --noproxy '*' 'http://169.254.169.254/metadata/instance/network/interface/0/ipv4/ipAddress/0/publicIpAddress?api-version=2021-02-01&format=text')
echo "Public address from Azure metadata: $expected"
# Some VM agent versions omit the public IP on NICs with a Standard IP.
resolved=$(getent ahostsv4 "$host" | awk 'NR==1 {print $1}')
echo "Address from DNS: $resolved"
test -n "$resolved"
if [ -n "$expected" ]; then test "$resolved" = "$expected"; fi
certbot certonly --standalone --non-interactive --agree-tos --register-unsafely-without-email --keep-until-expiring --key-type rsa -d "$host"
openssl x509 -in "/etc/letsencrypt/live/$host/fullchain.pem" -noout -dates -subject -issuer
echo PREPARE_OK
