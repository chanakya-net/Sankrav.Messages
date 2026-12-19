# MessageBridge.Contracts

The existing V1 WhatsApp and email messages keep their original protobuf fields. Use `MessageBridge.Contracts.V2.SendUtilityCommand` with the matching publisher for shared utility templates. Supply the destination, application and tenant, stable message ID, transaction and consent references, UTC deadline, exact locale, logical key and ordered fields from the product manifest. An attachment needs a registered opaque object reference. SecureLink requires a complete product URL and no object reference.

The publisher protects the v2 broker payload and selects the configured application queue. Do not send a raw v2 command to a legacy queue. See the [Phase 2 guide](https://github.com/chanakya-net/whatsapp-messaging/blob/main/docs/phase-2.md).
