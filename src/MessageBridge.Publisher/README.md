MessageBridge Publisher

Typed RabbitMQ publisher for WhatsApp and email confirmation messages.

- Use `AddMessageBridgePublisher(...)` for DI registration with a running MassTransit RabbitMQ bus. Match the worker EnvironmentPrefix.
- Publish via `IMessageBridgePublisher.PublishWhatsAppMessageAsync(...)`.
- Publish via `IMessageBridgePublisher.PublishEmailConfirmationAsync(...)`.

The package handles request normalization, ID/correlation generation, tenant validation,
and RabbitMQ/protobuf transport details internally.

## Utility templates

Use `PublishUtilityAsync` with `MessageBridge.Contracts.V2.SendUtilityCommand` or the matching EF package’s `EnqueueUtilityAsync`. Set a nonempty environment prefix, UtilityApplication and UtilityKeyVariable. Keep a stable message ID and UTC expiry. Supply ordered values from the product manifest and a document reference or approved product link only for a matching variant. The receiving worker must already have its isolated v2 route. See [setup and compatibility](https://github.com/chanakya-net/whatsapp-messaging/blob/main/docs/phase-2.md).
