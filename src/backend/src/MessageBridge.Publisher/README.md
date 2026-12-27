# MessageBridge.Publisher

Register `AddMessageBridgePublisher(...)` with a running MassTransit RabbitMQ bus. Match the worker's environment prefix. Products choose recipients, issue codes and schedule campaigns.

## WhatsApp templates

Use `PublishUtilityAsync` with `MessageBridge.Contracts.V2.SendUtilityCommand` or the matching EF package’s `EnqueueUtilityAsync`. Set a nonempty environment prefix, UtilityApplication and UtilityKeyVariable. Keep a stable message ID and UTC expiry. Supply ordered values from the product manifest and a document reference or approved product link only for a matching variant. The receiving worker must already have its isolated v2 route.

Use the [contract instructions](https://github.com/chanakya-net/Sankrav.Messages/blob/main/src/backend/src/MessageBridge.Contracts/README.md) for category, consent and deadline requirements. For a copy-code template, start with an otherwise complete request using the assigned template ID, locale and a deadline within the code lifetime.

```csharp
request.TemplateCategory = "AUTHENTICATION";
request.BodyParameters.Add(new ComponentValue { Name = "1", Value = code });
await publisher.PublishUtilityAsync(request, cancellationToken);
```

For promotions set `request.TemplateCategory = "MARKETING"` and supply the approved template's parameters.
