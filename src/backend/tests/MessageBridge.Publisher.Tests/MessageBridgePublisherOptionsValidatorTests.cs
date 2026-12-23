using FluentAssertions;
using MessageBridge.Publisher;
using MessageBridge.Publisher.Internal;

namespace MessageBridge.Publisher.Tests;

[Trait("Category", "Unit")]
public sealed class MessageBridgePublisherOptionsValidatorTests
{
    private readonly MessageBridgePublisherOptionsValidator _validator = new();

    [Theory]
    [InlineData("alerts", "", false, "uri", "key", true)]
    [InlineData("alerts", "legacy", false, "uri", "key", false)]
    [InlineData("alerts", "", true, "uri", "key", false)]
    [InlineData("Bad ID", "", false, "uri", "key", false)]
    [InlineData("alerts", "", false, "", "key", false)]
    [InlineData("alerts", "", false, "uri", " ", false)]
    public void Application_routes_require_dedicated_credentials_and_no_tenants(
        string app, string tenant, bool allowlist, string uri, string key, bool valid)
    {
        var result = _validator.Validate(null, new MessageBridgePublisherOptions
        {
            ApplicationOnly = true,
            UtilityApplication = app,
            DefaultTenantId = tenant,
            AllowedTenantIds = allowlist ? ["tenant"] : [],
            UtilityConnectionVariable = uri,
            UtilityKeyVariable = key
        });
        result.Succeeded.Should().Be(valid);
    }

    [Fact]
    public void Validate_WithoutDefaultTenant_Fails()
    {
        var result = _validator.Validate(null, new MessageBridgePublisherOptions { DefaultTenantId = "" });

        result.Failed.Should().BeTrue();
    }

    [Theory]
    [InlineData("", "whatsapp.send", "email.confirmation")]
    [InlineData("exchange", "", "email.confirmation")]
    [InlineData("exchange", "whatsapp.send", "")]
    public void Validate_WithoutExchangeOrRoutingKey_Fails(
        string exchange,
        string whatsAppRoutingKey,
        string emailRoutingKey)
    {
        var result = _validator.Validate(null, new MessageBridgePublisherOptions
        {
            DefaultTenantId = "tenant",
            ExchangeName = exchange,
            WhatsAppRoutingKey = whatsAppRoutingKey,
            EmailRoutingKey = emailRoutingKey,
        });

        result.Failed.Should().BeTrue();
    }

    [Fact]
    public void Validate_WithEmptyAllowedTenant_Fails()
    {
        var result = _validator.Validate(null, new MessageBridgePublisherOptions
        {
            DefaultTenantId = "tenant",
            AllowedTenantIds = ["tenant", ""],
        });

        result.Failed.Should().BeTrue();
    }

    [Fact]
    public void Validate_WithValidOptions_Succeeds()
    {
        var result = _validator.Validate(null, new MessageBridgePublisherOptions
        {
            DefaultTenantId = "tenant",
            AllowedTenantIds = ["tenant"],
        });

        result.Succeeded.Should().BeTrue();
    }
}
