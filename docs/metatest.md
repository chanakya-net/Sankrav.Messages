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
2. Use **Check status** to refresh the same request without sending again. Queued means the broker accepted the request. Accepted means the provider accepted it. Confirm delivery on the test phone. The optional [callback profile](phase-3.md#local-webhook-service) adds delivery evidence. Use View timeline to inspect it. For Held or Unconfirmed, keep the request ID and investigate before starting a new send.
3. To test a utility template, use synthetic examples only. Refresh provider status and publish the approved UTILITY revision to `metatest`. Open that revision in the editor and confirm the test send. The worker uses the `test-shop` tenant.

Submitting templates to Meta is a separate action. It is off by default. To enable it, set `MB_META_TEMPLATE_WRITES=true` and rerun startup. The greeting needs no template submission.

## Optional utility features

For dynamic links, set `MB_META_LINK_PREFIX` to a trusted HTTPS prefix before the first product bootstrap. For media template submissions supply the Meta App ID. Media sends also need worker access to storage through managed identity, a scoped container and prefix (`MB_META_BLOB_CONTAINER`, `MB_META_BLOB_PREFIX`), and file registration using `MB_META_FILE_REGISTRATION` and `/product/files`. Set `MB_META_TEST_PDF` or `MB_META_TEST_IMAGE` to the registered object reference for this product and tenant. Local Compose does not provision cloud storage or identity.

## Stop and retain data

```sh
docker compose --env-file .env.metatest -f docker-compose.metatest.yml down
```

## Utility template validation

Use **Validate** before saving. Fix the field messages shown above **Submit for review** on a saved draft. Saving an incomplete draft does not contact Meta. The API rechecks the saved content under the catalog lock before queuing creation, including when a client bypasses the UI.

| Area | Checks for the supported utility editor |
| --- | --- |
| Identity | A logical key, friendly name, purpose and configured locale are required. The server generates a lowercase provider name and maps the locale to Meta's format. Search WhatsApp Manager by the provider name shown on the revision. |
| Components | One required body up to 1,024 characters. Optional text header and static footer up to 60 characters each. A text header can have one variable. An image or PDF replaces the text header and needs a synthetic sample. |
| Variables | Use matching double braces. Choose unique lowercase names with underscores or consecutive numbers from 1 within each component. Supply a correctly typed synthetic example for each field. Keep fixed text around the body variables. |
| Buttons | Up to ten, including at most two URL buttons. Group quick replies together and URL buttons together. Use distinct static labels. A secure link needs one URL. Use a trusted HTTPS prefix and an example suffix. Leave room for the variable within 2,000 characters. |
| Duplicates | In MetaTest, compare the trimmed body and footer against submitted or submitting revisions known locally for this account and language. Templates created elsewhere may only be detected by Meta. |
| Content | Describe the specific transaction or service the customer requested. Avoid promotional or authentication content and requests for sensitive identifiers. The local wording filters cover common patterns only. |

MessageBridge applies some stricter local checks. Examples include 25-character button labels, separate adjacent variables, limits on whitespace and a minimum of **two fixed words per body variable plus one** for bodies with variables. Meta documents the risk of excessive variables without specifying a universal word-count threshold. For four variables this local rule requires nine fixed words. A refusal with subcode `2388293` keeps the numeric evidence and explains how to correct the body. Create a corrected revision and submit it separately.

Meta decides category, language suitability, account limits, duplicate content, media quality and policy compliance. Passing local validation cannot guarantee approval. **In review** means Meta received the submission. Wait for approval and refresh status before publishing or sending.

See Meta's [template fundamentals](https://developers.facebook.com/documentation/business-messaging/whatsapp/templates/overview), [component limits](https://developers.facebook.com/documentation/business-messaging/whatsapp/templates/components), [review criteria](https://developers.facebook.com/documentation/business-messaging/whatsapp/templates/template-review) and [category guidance](https://developers.facebook.com/documentation/business-messaging/whatsapp/templates/template-categorization).
