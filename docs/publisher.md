# MessageBridge Publisher Guide

Use the [governed product contract](phase-4.md#product-operations) for contact evidence, cancellations and scoped history. Preserve the original occurrence ID and expiry across retries.

## Typed utility messages

Use `IMessageBridgePublisher.PublishUtilityAsync(SendUtilityCommand, cancellationToken)` after commit or `IMessageBridgeOutboxWriter.EnqueueUtilityAsync(SendUtilityCommand, cancellationToken)` inside the product transaction. Store the stable message ID and deadline with the business decision. Configure `UtilityApplication`, `UtilityKeyVariable`, `DefaultTenantId`, allowed tenants and a nonempty `EnvironmentPrefix`. Only the product and its receiving worker receive the per-application key. Configure and start the receiving queue before publishing.

[The sample receipt](../samples/MessageBridge.SampleClient/SamplePublisher.cs) uses the seeded field order. For the PDF variant add `Document = new Document { ObjectRef = "doc-demo-1042-v1", Filename = "INV-1042.pdf" }` and use a registered file and an explicit matching invoice schema. For an approved link use `Document = new Document { DeliveryMode = "SecureLink", Url = productUrl }`. For an approved image use delivery mode `Image` with a scoped object reference. Never combine a URL and a file reference. A transport acknowledgment does not establish provider acceptance. See [configuration and examples](phase-2.md).

The component values are display strings. Use day first with a four-digit year and consistent separators. `15/01/2027`, `15-01-2027` and `15.01.2027` all mean 15 January. ISO dates such as `2027-01-15` and English month names such as `15 January 2027` are also supported. The worker forwards the original spelling. Invoice references may contain slash-separated parts such as `INV/2026-27/1042`. Amounts accept `INR 1,250.00`, `Rs. 1,250.00` and `₹ 1,250.00`. Keep every value within its published length limit. The opaque transaction ID is separate from the displayed invoice number.

Promotional wording is checked in template copy. Text values can contain names such as `Special Offers Mart` in any named or numbered field. Products must supply only the approved transactional data. Do not insert promotions or other messages into parameters. Text validation still rejects authentication phrases, inline URLs, braces and control characters.

For SecureLink supply the exact approved prefix followed by the product path and query, for example `2026/1042?token=demo%2Fvalue&v=1` or `?token=demo%2Fvalue`. The full suffix must fit the approved button limit. The worker preserves case, percent escapes, slashes and query order. Avoid fragments, storage signatures and traversal segments. Never log the complete URL.

`MessageBridge.Publisher` provides a typed API for publishing WhatsApp and email confirmation commands.

## API Surface

`IMessageBridgePublisher` exposes:

- `Task<ErrorOr<MessageBridgePublisherResult>> PublishWhatsAppMessageAsync(SendWhatsAppMessageRequest request, CancellationToken cancellationToken = default)`
- `Task<ErrorOr<MessageBridgePublisherResult>> PublishEmailConfirmationAsync(SendEmailConfirmationRequest request, CancellationToken cancellationToken = default)`

The result type is `MessageBridgePublisherResult`, which includes the resolved `MessageId`, `CorrelationId`, and `TenantId`.

## Direct Mode

Register a MassTransit RabbitMQ bus, keep publisher confirmations enabled, and start the bus before publishing. Supply the worker environment prefix. Reuse a stable business ID across retries. Only `hello_world` supports zero parameters. For the synthetic `jaspers_market_order_confirmation_v1` fixture set `TestOrderDeliveryDate` to a `DateOnly`. The publisher supplies three positional parameters. Both test templates require `en-US` and an empty free-text `Body`. See [Phase 1](phase-1.md) for test restrictions.

```csharp
services.AddMessageBridgePublisher(opts =>
{
    opts.EnvironmentPrefix = "local";
    opts.DefaultTenantId = "local-test";
    opts.ExchangeName = "messagebridge.commands";
    opts.WhatsAppRoutingKey = "whatsapp.send";
    opts.EmailRoutingKey = "email.confirmation";
});

var publisher = serviceProvider.GetRequiredService<IMessageBridgePublisher>();

var result = await publisher.PublishWhatsAppMessageAsync(new SendWhatsAppMessageRequest
{
    TenantId = "local-test",
    PhoneNumber = "+1234567890",
    TemplateId = "hello_world",
    LanguageCode = "en-US"
});
```

Direct mode behavior:

- Validates the request before publish
- Generates `MessageId` when omitted
- Generates `CorrelationId` from trace context or ULID when omitted
- Returns `ErrorOr<MessageBridgePublisherResult>`

## Outbox Mode

Use outbox mode when you need the publish request to be stored with your database transaction and dispatched later by hosted services.

```csharp
services.AddDbContextFactory<AppDbContext>(opts => opts.UseNpgsql(connectionString));
services.AddMessageBridgeOutboxPublisher<AppDbContext>(opts =>
{
    opts.BatchSize = 100;
    opts.Concurrency = 4;
    opts.PollIntervalMilliseconds = 500;
    opts.MaxRetryAttempts = 3;
    opts.RetryDelayMilliseconds = 50;
    opts.RetryBackoffMultiplier = 2.0;
    opts.CleanupEnabled = true;
    opts.CleanupRetentionHours = 24;
    opts.CleanupBatchSize = 500;
});
```

Keep the direct publisher registration. Call `modelBuilder.ConfigureMessageBridgeOutbox()` and migrate the product database. In a scope containing the caller's context, enqueue alongside the business update.

```csharp
await using var transaction = await db.Database.BeginTransactionAsync(ct);
var result = await writer.EnqueueWhatsAppAsync(new SendWhatsAppMessageRequest
{
    MessageId = businessEventId,
    PhoneNumber = testRecipient,
    TemplateId = "hello_world",
    LanguageCode = "en-US"
}, ct);
if (result.IsError) return;
await db.SaveChangesAsync(ct);
await transaction.CommitAsync(ct);
```

Resolve `IMessageBridgeOutboxWriter` in that same scope. The typed writer protects the payload and only tracks the row. A rollback emits nothing. Keep keys available across restarts and replicas. The low-level `WriteAsync` exists for legacy envelopes only.

The package also exposes `AddMessageBridgeOutboxDispatcher<TContext>` and `AddMessageBridgeOutboxCleanup<TContext>` if you want those hosted services separately.

Outbox configuration options:

- `BatchSize` - messages read per dispatch batch
- `Concurrency` - parallel publishes per batch
- `PollIntervalMilliseconds` - dispatcher polling interval
- `MaxRetryAttempts` - retry attempts per message publish cycle
- `RetryDelayMilliseconds` - delay before the first retry
- `RetryBackoffMultiplier` - multiplier applied to each retry delay
- `CleanupEnabled` - enables cleanup hosted service
- `CleanupRetentionHours` - keep published rows for this long
- `CleanupBatchSize` - rows removed per cleanup pass
- `CleanupIntervalMilliseconds` - cleanup polling interval

## Request DTOs

### WhatsApp Request DTO

`SendWhatsAppMessageRequest` includes:

- `TenantId`
- `PhoneNumber`
- `TemplateId`
- `Body`
- `LanguageCode`
- `MessageId`
- `CorrelationId`

### Email Request DTO

`SendEmailConfirmationRequest` includes:

- `TenantId`
- `Email`
- `ConfirmationCode`
- `MessageId`
- `CorrelationId`

## Tenant Behavior

Tenant handling matches the current options and validators:

- `DefaultTenantId` is required during registration
- If a request omits `TenantId`, the default tenant is used
- `AllowedTenantIds` can restrict publishing to an allow-list

```csharp
services.AddMessageBridgePublisher(opts =>
{
    opts.DefaultTenantId = "dev-tenant";
    opts.AllowedTenantIds = ["dev-tenant", "qa-tenant"];
});
```

## Sample Usage

### WhatsApp

```csharp
var whatsappResult = await publisher.PublishWhatsAppMessageAsync(
    new SendWhatsAppMessageRequest
    {
        TenantId = "acme-corp",
        PhoneNumber = "+14155550100",
        TemplateId = "order-confirmation",
        Body = "Your order #12345 is confirmed.",
        LanguageCode = "en-US",
        CorrelationId = "order-12345"
    });

if (whatsappResult.IsError)
{
    logger.LogWarning("Publish failed: {Errors}", whatsappResult.Errors);
    return;
}

logger.LogInformation("Published message {MessageId}", whatsappResult.Value.MessageId);
```

### Email

```csharp
var emailResult = await publisher.PublishEmailConfirmationAsync(
    new SendEmailConfirmationRequest
    {
        TenantId = "acme-corp",
        Email = "user@example.com",
        ConfirmationCode = confirmationCode,
        CorrelationId = "signup-12345"
    });
```

## Error Handling

The publisher returns `ErrorOr<MessageBridgePublisherResult>`.

- Validation failures are returned as `Error.Validation(...)`
- Transport failures in direct mode bubble up from the transport implementation
- Callers should inspect `IsError` before using `Value`

## Security Notes

- Never log full message bodies or confirmation codes
- Never put secrets in request DTOs
- Treat tenant IDs and correlation IDs as metadata, not credentials
- Use environment variables or a secrets provider for connection strings and broker credentials

For [live approval](phase-5.md#live-controls), preserve the approved message ID, application, tenant, consent reference and revision across outbox retries. Never mint a replacement ID to bypass an uncertain outcome.
