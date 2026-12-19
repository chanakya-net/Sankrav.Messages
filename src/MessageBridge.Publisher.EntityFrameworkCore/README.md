# MessageBridge.Publisher.EntityFrameworkCore

Use this package with the matching MessageBridge.Publisher and MessageBridge.Contracts versions. Call `ConfigureMessageBridgeOutbox()` in the product EF model, migrate the outbox columns, and register `AddDbContextFactory<TContext>`, `AddMessageBridgePublisher` and `AddMessageBridgeOutboxPublisher<TContext>`.

Within the product transaction, resolve the scoped `IMessageBridgeOutboxWriter`, call `EnqueueUtilityAsync`, check the result and save the shared context. Use one stable message ID and one fixed UTC deadline per business decision. Protect and persist the Data Protection key ring across dispatcher restarts. Reuse the Phase 1 protected outbox schema. Deploy the matching v2 consumer first. A published row records transport progress only.

See [compatibility and rollback](https://github.com/chanakya-net/whatsapp-messaging/blob/main/docs/phase-2.md#compatibility-and-rollback).
