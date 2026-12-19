#!/bin/sh
# Apply to a dedicated pre-provisioned product principal, after the service creates topology.
set -eu
[ "$#" -eq 4 ] || { echo 'usage: producer-permissions.sh vhost environment application principal' >&2; exit 2; }
case "$2" in ''|*[!a-zA-Z0-9_-]*) exit 2;; esac
case "$3" in ''|*[!a-z0-9-]*|[!a-z]*) exit 2;; esac
[ "${#3}" -le 40 ] && [ -n "$1" ] && [ -n "$4" ] || exit 2
exec rabbitmqctl set_permissions -p "$1" "$4" '^$' "^$2-utility-v2-$3$" "^$2-delivery-$3$"
