# MessageBridge.Contracts

Deploy compatible readers before enabling writers. Preserve V1 field numbers. For shared WhatsApp templates use the matching V2 publisher and its isolated route. Never send a raw command to a legacy queue.

Use the published manifest's category, locale, logical key and ordered inputs. Supply the destination, application, transaction and consent references. Omit tenant identity for application-only sending. Keep the same message ID and UTC deadline across retries. Use a registered opaque reference for attachments or a complete approved URL alone for SecureLink.

## Authentication

- Send copy codes as strings in body field `1` to preserve leading zeros. Omit headers, documents and buttons. For library templates follow the manifest's code position. Send only the last four digits for LastFour.
- For `verify_otp_usecase`, supply field `2` only for a variable purpose (up to 60 characters). Never rely on preview examples.
- Respect the earliest of code expiry, the template's expiry notice and the applicable 90-minute ceiling. Never put a real code in a template, transaction reference or log.
- Bind each code to one job and action. For a value like `J1042-483921`, the public job reference adds no secrecy. Supply the complete value, generate the random part independently and enforce single use, expiry and attempt limits.

## Marketing

Check current opt-in and opt-out status before sending. Supply a consent reference specific to the promotion and verify that the recipient and template are covered.
