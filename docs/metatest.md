# Send a WhatsApp test message locally

Use the standalone MetaTest project for real WhatsApp messages to one verified recipient. Plain `docker compose up` keeps the simulation on port 5187. The two projects can run together. MetaTest has separate PostgreSQL, RabbitMQ, operator credentials, cookies and persistent volumes. Do not combine the two Compose files with multiple `-f` flags.

## Configure once

Use Docker Compose with support for `!override` and `!reset`, Bash and OpenSSL. In your Meta developer app, open WhatsApp → API Setup and select the **test** sender. Add and verify a consenting recipient there. From the repository root run

```sh
./eng/configure-metatest.sh
```

Enter the test WhatsApp Business Account ID, the Phone Number ID (check it again against the test sender when prompted), and the verified recipient in international format with a leading `+`. Leave App ID blank for text tests. Enter a temporary token for that account with `whatsapp_business_messaging` for sends and `whatsapp_business_management` for catalog access. The token prompt hides input.

The helper generates local keys and passwords and refuses to overwrite `.env.metatest`. Keep this private file on your machine. Git and Docker builds ignore it, but anyone with Docker access can inspect container environment values. Avoid sharing resolved Compose output. When a token expires, replace only `MB_META_TOKEN` in the file and rerun the startup command. Preserve the generated credentials for existing volumes.

## Start and sign in

```sh
docker compose --env-file .env.metatest -f docker-compose.metatest.yml up --build -d --wait
docker compose --env-file .env.metatest -f docker-compose.metatest.yml exec -T admin cat /local/initial-password
```

Open [MetaTest templates](https://localhost:5188/templates) using the local self-signed certificate. Sign in as `local-admin` with the generated password. Startup creates the metatest product and starts the UI, API, migrations, database, broker and worker. Startup does not request a test send.

## Send and check status

1. On Templates, choose **Send Test Message** for the built-in `hello_world` greeting. Check the masked recipient and confirm **Send once**. The server supplies the destination. Each new confirmation can send a real message.
2. Use **Check status** to refresh the same request without sending again. Queued means the broker accepted the request. Accepted means the provider accepted it. Confirm delivery on the test phone. This setup does not collect delivery webhooks. For Held or Unconfirmed, keep the request ID and investigate before starting a new send.
3. To test a utility template, use synthetic examples only. Refresh provider status and publish the approved UTILITY revision to `metatest`. Open that revision in the editor and confirm the test send. The worker uses the `test-shop` tenant.

Submitting templates to Meta is a separate action. It is off by default. To enable it, set `MB_META_TEMPLATE_WRITES=true` and rerun startup. The greeting needs no template submission.

## Optional utility features

For dynamic links, set `MB_META_LINK_PREFIX` to a trusted HTTPS prefix before the first product bootstrap. For media template submissions supply the Meta App ID. Media sends also need worker access to storage through managed identity, a scoped container and prefix (`MB_META_BLOB_CONTAINER`, `MB_META_BLOB_PREFIX`), and file registration using `MB_META_FILE_REGISTRATION` and `/product/files`. Set `MB_META_TEST_PDF` or `MB_META_TEST_IMAGE` to the registered object reference for this product and tenant. Local Compose does not provision cloud storage or identity.

## Stop and retain data

```sh
docker compose --env-file .env.metatest -f docker-compose.metatest.yml down
```
