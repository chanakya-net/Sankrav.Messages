MessageBridge Publisher

Typed RabbitMQ publisher for WhatsApp and email confirmation messages.

- Use `AddMessageBridgePublisher(...)` for DI registration with a running MassTransit RabbitMQ bus. Match the worker EnvironmentPrefix.
- Publish via `IMessageBridgePublisher.PublishWhatsAppMessageAsync(...)`.
- Publish via `IMessageBridgePublisher.PublishEmailConfirmationAsync(...)`.

The package handles request normalization, ID/correlation generation, tenant validation,
and RabbitMQ/protobuf transport details internally.
