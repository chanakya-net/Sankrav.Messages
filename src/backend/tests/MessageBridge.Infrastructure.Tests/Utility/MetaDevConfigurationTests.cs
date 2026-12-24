using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Providers;
using Microsoft.Extensions.Configuration;
using Shouldly;

namespace MessageBridge.Infrastructure.Tests.Utility;

[Trait("Category", "Unit")]
public sealed class MetaDevConfigurationTests : IDisposable
{
    private const string Sender = WhatsAppOptions.SectionName + ":";
    private readonly string _token = Guid.NewGuid().ToString("N");
    private readonly string _digest = Guid.NewGuid().ToString("N");
    private readonly ConfigurationManager _config;

    public MetaDevConfigurationTests()
    {
        _config = new ConfigurationManager
        {
            ["Utility:Environment"] = "dev",
            ["Utility:Rules:Enabled"] = "true",
            ["Utility:Rules:Notice"] = "notice-v1",
            ["Utility:Rules:ConsentDays"] = "30",
            ["Utility:Rules:SenderPerSecond"] = "1",
            ["Utility:Rules:RecipientPerMinute"] = "1",
            [Sender + "Mode"] = "MetaDev",
            [Sender + "GraphVersion"] = "v25.0",
            [Sender + "WabaId"] = "111111",
            [Sender + "PhoneNumberId"] = "222222",
            [Sender + "TokenEnvironmentVariable"] = _token,
            [Sender + "DigestKeyEnvironmentVariable"] = _digest,
            [Sender + "DevApplications:0"] = "retail",
            [Sender + "DevApplications:1"] = "sankrav-garage"
        };
        Environment.SetEnvironmentVariable(_token, new string('t', 40));
        Environment.SetEnvironmentVariable(_digest, new string('d', 40));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(_token, null);
        Environment.SetEnvironmentVariable(_digest, null);
        ((IDisposable)_config).Dispose();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(36500)]
    public void Accepts_governed_dev_routes_at_consent_boundaries(int days)
    {
        _config["Utility:Rules:ConsentDays"] = days.ToString(System.Globalization.CultureInfo.InvariantCulture);
        _config["Utility:Locales:0"] = "en-IN";
        var settings = CatalogSettings.Load(_config);
        settings.Scope.ShouldBe("dev:MetaDev:111111");
        settings.Rules.ConsentDays.ShouldBe(days);
        settings.Locales.ShouldBe(["en-IN"]);
        settings.Sender.DevApplications.ShouldBe(["retail", "sankrav-garage"]);
        CatalogClient.CatalogAccess(settings.Sender).ShouldBeTrue();
    }

    [Fact]
    public void Needs_no_age_limit_when_consents_end_on_their_own_date()
    {
        CatalogSettings.Load(_config).Rules.ConsentUntilEndDate.ShouldBeFalse();
        _config["Utility:Rules:ConsentDays"] = null;
        Assert.Throws<InvalidOperationException>(() => CatalogSettings.Load(_config));
        _config["Utility:Rules:ConsentUntilEndDate"] = "true";
        CatalogSettings.Load(_config).Rules.ConsentUntilEndDate.ShouldBeTrue();
    }

    [Theory]
    [InlineData("Environment", "production")]
    [InlineData("Rules:Enabled", "false")]
    [InlineData("Rules:MigrationApplication", "retail")]
    [InlineData("Bindings:retail:KeyVariable", "legacy")]
    [InlineData("Rules:Notice", "")]
    [InlineData("Rules:ConsentDays", "0")]
    [InlineData("Rules:ConsentDays", "36501")]
    [InlineData("Rules:SenderPerSecond", "0")]
    [InlineData("Rules:RecipientPerMinute", "-1")]
    public void Rejects_ungoverned_routes_and_invalid_consent_or_rate_limits(string setting, string value)
    {
        _config["Utility:" + setting] = value;
        Assert.Throws<InvalidOperationException>(() => CatalogSettings.Load(_config))
            .Message.ShouldContain("Dev Meta");
    }

    [Theory]
    [InlineData("GraphVersion", "v24.0")]
    [InlineData("WabaId", "invalid")]
    [InlineData("PhoneNumberId", "0")]
    [InlineData("AllowedTestSenderId", "222222")]
    [InlineData("AllowedTestRecipient", "+14155552671")]
    [InlineData("Live:Enabled", "true")]
    [InlineData("Live:Account", "111111")]
    [InlineData("Live:Sender", "222222")]
    [InlineData("Live:Release", "production")]
    [InlineData("Live:CatalogTokenVariable", "LIVE_CATALOG")]
    [InlineData("DevApplications:1", "retail")]
    [InlineData("DevApplications:1", "metatest")]
    [InlineData("DevApplications:1", "invalid app")]
    public void Rejects_invalid_assets_mixed_modes_and_unsafe_application_lists(string setting, string value)
    {
        _config[Sender + setting] = value;
        CatalogClient.CatalogAccess(CatalogSettings.Load(_config).Sender).ShouldBeFalse();
    }

    [Fact]
    public void Rejects_empty_application_list_and_production_approvals()
    {
        var sender = CatalogSettings.Load(_config).Sender;
        sender.DevApplications = [];
        CatalogClient.CatalogAccess(sender).ShouldBeFalse();
        sender.DevApplications = ["retail"];
        sender.Live.Approvals = [new("retail", "tenant", Guid.NewGuid(), "consent", "id", DateTimeOffset.UtcNow.AddHours(1))];
        CatalogClient.CatalogAccess(sender).ShouldBeFalse();
    }

    [Fact]
    public void Rechecks_the_token_and_digest_on_rotation()
    {
        var sender = CatalogSettings.Load(_config).Sender;
        Environment.SetEnvironmentVariable(_token, null);
        CatalogClient.CatalogAccess(sender).ShouldBeFalse();
        Environment.SetEnvironmentVariable(_token, new string('t', 39) + " ");
        CatalogClient.CatalogAccess(sender).ShouldBeFalse();
        Environment.SetEnvironmentVariable(_token, new string('d', 40));
        CatalogClient.CatalogAccess(sender).ShouldBeFalse();
        Environment.SetEnvironmentVariable(_digest, "short");
        CatalogClient.CatalogAccess(sender).ShouldBeFalse();
        Assert.Throws<InvalidOperationException>(() => CatalogSettings.Load(_config));
        Environment.SetEnvironmentVariable(_digest, null);
        CatalogClient.CatalogAccess(sender).ShouldBeFalse();
        Assert.Throws<InvalidOperationException>(() => CatalogSettings.Load(_config));
        Environment.SetEnvironmentVariable(_digest, new string('k', 40));
        CatalogClient.CatalogAccess(sender).ShouldBeTrue();
    }
}
