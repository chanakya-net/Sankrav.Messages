MessageBridge Publisher

Typed RabbitMQ publisher for WhatsApp and email confirmation messages.

- Use `AddMessageBridgePublisher(...)` for DI registration with a running MassTransit RabbitMQ bus. Match the worker EnvironmentPrefix.
- Publish via `IMessageBridgePublisher.PublishWhatsAppMessageAsync(...)`.
- Publish via `IMessageBridgePublisher.PublishEmailConfirmationAsync(...)`.

The package handles request normalization, ID/correlation generation, tenant validation,
and RabbitMQ/protobuf transport details internally.

## WhatsApp templates

Use `PublishUtilityAsync` with `MessageBridge.Contracts.V2.SendUtilityCommand` or the matching EF package’s `EnqueueUtilityAsync`. Set a nonempty environment prefix, UtilityApplication and UtilityKeyVariable. Keep a stable message ID and UTC expiry. Supply ordered values from the product manifest and a document reference or approved product link only for a matching variant. The receiving worker must already have its isolated v2 route.

The existing V2 methods support all three categories. Use the [contract instructions](../MessageBridge.Contracts/README.md) for category, consent and deadline requirements. For a copy-code template, start with an otherwise complete request using the assigned template ID, locale and a deadline within the code lifetime.

```csharp
request.TemplateCategory = "AUTHENTICATION";
request.BodyParameters.Add(new ComponentValue { Name = "1", Value = code });
await publisher.PublishUtilityAsync(request, cancellationToken);
```

For promotions set `request.TemplateCategory = "MARKETING"` and supply the approved template's parameters. The service does not generate OTPs, choose marketing recipients or schedule campaigns.
