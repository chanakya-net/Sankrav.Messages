using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Providers;
using Sankrav.Identity.Client;
using Shouldly;

namespace MessageBridge.Admin.Tests;

public sealed class DeploymentPolicyTests
{
    [Theory]
    [InlineData(WhatsAppMode.Simulated, "messages-sim", "local", true)]
    [InlineData(WhatsAppMode.MetaTest, "messages-metatest", "local", true)]
    [InlineData(WhatsAppMode.MetaTest, "messages-sim", "local", false)]
    [InlineData(WhatsAppMode.MetaDev, "messages-dev", "dev", true)]
    [InlineData(WhatsAppMode.MetaDev, "messages-dev", "production", false)]
    [InlineData(WhatsAppMode.MetaDev, "messages-sim", "dev", false)]
    [InlineData(WhatsAppMode.Disabled, "messages", "test", false)]
    [InlineData(WhatsAppMode.MetaLive, "messages-metatest", "production", false)]
    [InlineData(WhatsAppMode.MetaLive, "messages", "local", false)]
    [InlineData(WhatsAppMode.MetaLive, "messages", "production", true)]
    public void Sender_mode_must_match_deployment_and_private_receiver(
        WhatsAppMode mode, string product, string suffix, bool allowed)
    {
        var options = new IdentityClientOptions
        {
            Product = product,
            ClientId = $"{product}-web-{suffix}",
            PublicOrigin = "https://messages.example.org",
            Issuer = "https://accounts.example.org",
            LogoutReturnPath = "/auth/logout-callback",
            ReceiverOrigin = "https://receiver.internal.example.org"
        };
        var settings = new CatalogSettings { Environment = suffix, Sender = new WhatsAppOptions { Mode = mode } };
        OperatorFederation.Matches(options, settings).ShouldBe(allowed);
        if (!allowed)
        {
            return;
        }
        options.ClientId = "foreign-web-local";
        OperatorFederation.Matches(options, settings).ShouldBeFalse();
        options.ClientId = $"{product}-web-{suffix}";
        options.RequiredMethods = ["password"];
        OperatorFederation.Matches(options, settings).ShouldBeFalse();
        options.RequiredMethods = ["mfa"];
        options.LogoutReturnPath = "/bad";
        OperatorFederation.Matches(options, settings).ShouldBeFalse();
    }

    [Theory]
    [InlineData("https://accounts.example.org", "https://messages.example.org", null)]
    [InlineData("https://accounts.example.org", "https://messages.example.org", "https://messages.example.org")]
    [InlineData("https://accounts.sankrav.test:8443", "https://messages.example.org", "https://receiver.internal.example.org")]
    [InlineData("https://accounts.example.org", "https://messages.sankrav.test:5187", "https://receiver.internal.example.org")]
    [InlineData("https://accounts.example.org", "https://messages.example.org", "https://receiver.sankrav.test")]
    public void Live_deployments_refuse_local_or_shared_origins(string issuer, string origin, string? receiver)
    {
        var options = new IdentityClientOptions
        {
            Product = "messages",
            ClientId = "messages-web-production",
            PublicOrigin = origin,
            Issuer = issuer,
            LogoutReturnPath = "/auth/logout-callback",
            ReceiverOrigin = receiver
        };
        var settings = new CatalogSettings { Sender = new WhatsAppOptions { Mode = WhatsAppMode.MetaLive } };
        OperatorFederation.Matches(options, settings).ShouldBeFalse();
    }
}
