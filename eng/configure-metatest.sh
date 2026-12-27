#!/usr/bin/env bash
# Keep secrets out of arguments, history, images and tracked files.
set -euo pipefail
umask 077
cd "$(dirname "$0")/.."
if [[ -e .env.metatest ]]; then
  echo 'Existing .env.metatest preserved. Edit it locally to rotate the token.' >&2
  exit 1
fi
read -rp 'Test WhatsApp Business Account ID: ' waba
read -rp 'Test phone number ID (not the phone number): ' phone
read -rp 'Confirm the test sender ID from Meta API Setup: ' sender
read -rp 'Verified, consenting test recipient (+country code and number): ' recipient
read -rp 'Meta App ID (optional for text-only tests): ' app
read -rsp 'Temporary access token: ' token
echo
if [[ ! $waba =~ ^[1-9][0-9]{4,24}$ || ! $phone =~ ^[1-9][0-9]{4,24}$ || $phone != "$sender" ||
      ! $recipient =~ ^\+[1-9][0-9]{6,14}$ || ! $token =~ ^[a-zA-Z0-9_.~-]{32,}$ ||
      ( -n $app && ! $app =~ ^[0-9]+$ ) ]]; then
  echo 'Check Meta IDs, matching test sender, recipient format and token.' >&2
  exit 1
fi
set -C
cat > .env.metatest <<ENV
MB_META_WABA_ID=$waba
MB_META_PHONE_ID=$phone
MB_META_ALLOWED_SENDER=$sender
MB_META_RECIPIENT=$recipient
MB_META_APP_ID=$app
MB_META_TOKEN=$token
MB_META_TEMPLATE_WRITES=false
MB_META_DATABASE_PASSWORD=$(openssl rand -hex 24)
MB_META_BROKER_PASSWORD=$(openssl rand -hex 24)
MB_META_DIGEST=$(openssl rand -hex 32)
MB_META_ROUTE=$(openssl rand -base64 32)
ENV
echo 'Configuration saved. Run sh eng/verify-identity-feed.sh first. Start with docker compose --env-file .env.metatest -f src/docker/docker-compose.metatest.yml up --build -d --wait'
