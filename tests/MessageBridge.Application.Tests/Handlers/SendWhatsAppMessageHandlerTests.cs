using ErrorOr;
using MessageBridge.Application.Abstractions;
using MessageBridge.Application.Handlers;
using MessageBridge.Application.Messages;
using MessageBridge.Application.Providers;
using Shouldly;
using Xunit;

namespace MessageBridge.Application.Tests.Handlers;

[Trait("Category", "Unit")]
public sealed class SendWhatsAppMessageHandlerTests
{
    [Fact]
    public async Task Handle_ShouldReturnSuccessResult_WhenProviderAcceptsMessage()
    {
        var command = new SendWhatsAppMessage(
            MessageId: "msg-001",
            TenantId: "tenant-1",
            RecipientPhoneNumber: "+15551234567",
            TemplateName: "welcome",
            TemplateLanguage: "en-US",
            TemplateParameters: new Dictionary<string, string> { ["firstName"] = "Ada" },
            CorrelationId: "corr-001",
            RequestedAtUtc: DateTimeOffset.UtcNow);

        var providerMock = new StubWhatsAppMessageSender();
        var tenantConfigMock = new StubTenantConfigurationProvider();
        var rateLimiterMock = new StubProviderRateLimiter();
        var handler = new SendWhatsAppMessageHandler(providerMock, tenantConfigMock, rateLimiterMock);

        var result = await handler.Handle(command);

        result.IsError.ShouldBeFalse();
        result.Value.ShouldBe(new Success());
        providerMock.SentMessages.ShouldContain(m =>
            m.RecipientPhoneNumber == command.RecipientPhoneNumber);
    }

    [Fact]
    public async Task Handle_ShouldReturnErrorResult_WhenProviderRejectsMessage()
    {
        var command = new SendWhatsAppMessage(
            MessageId: "msg-001",
            TenantId: "tenant-1",
            RecipientPhoneNumber: "+15551234567",
            TemplateName: "welcome",
            TemplateLanguage: "en-US",
            TemplateParameters: null,
            CorrelationId: null,
            RequestedAtUtc: DateTimeOffset.UtcNow);

        var providerMock = new StubWhatsAppMessageSender
        {
            FailWith = Error.Validation("Provider.RateLimited", "Too many requests")
        };
        var tenantConfigMock = new StubTenantConfigurationProvider();
        var rateLimiterMock = new StubProviderRateLimiter();
        var handler = new SendWhatsAppMessageHandler(providerMock, tenantConfigMock, rateLimiterMock);

        var result = await handler.Handle(command);

        result.IsError.ShouldBeTrue();
        result.FirstError.Code.ShouldBe("Provider.RateLimited");
    }

    [Fact]
    public async Task Handle_ShouldReturnErrorResult_WhenTenantConfigNotFound()
    {
        var command = new SendWhatsAppMessage(
            MessageId: "msg-001",
            TenantId: "tenant-invalid",
            RecipientPhoneNumber: "+15551234567",
            TemplateName: "welcome",
            TemplateLanguage: "en-US",
            TemplateParameters: new Dictionary<string, string>(),
            CorrelationId: "corr-001",
            RequestedAtUtc: DateTimeOffset.UtcNow);

        var providerMock = new StubWhatsAppMessageSender();
        var tenantConfigMock = new StubTenantConfigurationProvider
        {
            FailWith = Error.NotFound("Tenant.NotFound", "Tenant does not exist")
        };
        var rateLimiterMock = new StubProviderRateLimiter();
        var handler = new SendWhatsAppMessageHandler(providerMock, tenantConfigMock, rateLimiterMock);

        var result = await handler.Handle(command);

        result.IsError.ShouldBeTrue();
        result.FirstError.Code.ShouldBe("Tenant.NotFound");
        providerMock.SentMessages.ShouldBeEmpty();
    }

    [Fact]
    public async Task Handle_ShouldReturnErrorResult_WhenRateLimitExceeded()
    {
        var command = new SendWhatsAppMessage(
            MessageId: "msg-001",
            TenantId: "tenant-1",
            RecipientPhoneNumber: "+15551234567",
            TemplateName: "welcome",
            TemplateLanguage: "en-US",
            TemplateParameters: new Dictionary<string, string>(),
            CorrelationId: "corr-001",
            RequestedAtUtc: DateTimeOffset.UtcNow);

        var providerMock = new StubWhatsAppMessageSender();
        var tenantConfigMock = new StubTenantConfigurationProvider();
        var rateLimiterMock = new StubProviderRateLimiter
        {
            FailWith = Error.Validation("RateLimit.Exceeded", "Rate limit exceeded")
        };
        var handler = new SendWhatsAppMessageHandler(providerMock, tenantConfigMock, rateLimiterMock);

        var result = await handler.Handle(command);

        result.IsError.ShouldBeTrue();
        result.FirstError.Code.ShouldBe("RateLimit.Exceeded");
        providerMock.SentMessages.ShouldBeEmpty();
    }

    [Fact]
    public async Task Handle_ShouldReturnErrorResult_WhenStoreFailsToRecordMessage()
    {
        var command = new SendWhatsAppMessage(
            MessageId: "msg-001",
            TenantId: "tenant-1",
            RecipientPhoneNumber: "+15551234567",
            TemplateName: "welcome",
            TemplateLanguage: "en-US",
            TemplateParameters: new Dictionary<string, string>(),
            CorrelationId: "corr-001",
            RequestedAtUtc: DateTimeOffset.UtcNow);

        var providerMock = new StubWhatsAppMessageSender();
        providerMock.FailWith = Error.Failure("Store.WriteError", "Receipt unavailable");
        var tenantConfigMock = new StubTenantConfigurationProvider();
        var rateLimiterMock = new StubProviderRateLimiter();
        var handler = new SendWhatsAppMessageHandler(providerMock, tenantConfigMock, rateLimiterMock);

        var result = await handler.Handle(command);

        result.IsError.ShouldBeTrue();
        result.FirstError.Code.ShouldBe("WhatsApp.Held");
    }

    [Fact]
    public async Task Handle_ShouldPropagateCancellation_WhenProviderCancels()
    {
        var command = new SendWhatsAppMessage(
            "msg-001", "tenant-1", "+15551234567", "welcome", "en-US", null, null, DateTimeOffset.UtcNow);
        var providerMock = new StubWhatsAppMessageSender { Cancel = true };
        var handler = new SendWhatsAppMessageHandler(
            providerMock,
            new StubTenantConfigurationProvider(),
            new StubProviderRateLimiter());

        await Assert.ThrowsAsync<OperationCanceledException>(() => handler.Handle(command));
    }

    private sealed class StubWhatsAppMessageSender : IWhatsAppMessageSender
    {
        public List<WhatsAppMessage> SentMessages { get; } = [];
        public Error? FailWith { get; set; }
        public bool Cancel { get; set; }

        public async Task<WhatsAppReceipt> SendAsync(
            WhatsAppMessage message, string tenantId, CancellationToken cancellationToken = default)
        {
            if (Cancel)
            {
                throw new OperationCanceledException();
            }

            if (FailWith is not null)
            {
                return new WhatsAppReceipt(FailWith.Value.Type == ErrorType.Validation
                    ? WhatsAppOutcome.Rejected : WhatsAppOutcome.Held, FailWith.Value.Code);
            }

            SentMessages.Add(message);
            await Task.Delay(1, cancellationToken);
            return new WhatsAppReceipt(WhatsAppOutcome.Accepted, ProviderId: "opaque", AcceptedAt: DateTimeOffset.UtcNow);
        }
    }

    private sealed class StubTenantConfigurationProvider : ITenantConfigurationProvider
    {
        public Error? FailWith { get; set; }

        public async Task<ErrorOr<TenantConfiguration>> GetTenantConfigAsync(string tenantId)
        {
            if (FailWith is not null)
            {
                return FailWith.Value;
            }

            await Task.Delay(1);
            return new TenantConfiguration(tenantId, IsActive: true);
        }
    }

    private sealed class StubProviderRateLimiter : IProviderRateLimiter
    {
        public Error? FailWith { get; set; }

        public async Task<ErrorOr<Success>> CheckRateLimitAsync(string tenantId, string providerType)
        {
            if (FailWith is not null)
            {
                return FailWith.Value;
            }

            await Task.Delay(1);
            return new Success();
        }
    }
}
