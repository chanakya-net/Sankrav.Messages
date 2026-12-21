using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Providers;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Shouldly;

namespace MessageBridge.Infrastructure.Tests.Utility;

public sealed class CatalogProviderTests
{
    [Fact]
    public void Default_catalog_disables_provider_access()
    {
        using var config = new ConfigurationManager();
        var settings = CatalogSettings.Load(config);
        settings.Sender.Mode.ShouldBe(WhatsAppMode.Disabled);
        CatalogClient.CatalogAccess(settings.Sender).ShouldBeFalse();
    }

    [Theory]
    [InlineData("Utility:Environment", "local")]
    [InlineData("Utility:Rules:Enabled", "false")]
    [InlineData("Utility:Rules:MigrationApplication", "retail")]
    [InlineData("MessageBridge:WhatsApp:Live:Sender", "333333")]
    public void Live_catalog_requires_production_governance_and_matching_assets(string key, string value)
    {
        const string prefix = WhatsAppOptions.SectionName + ":";
        using var config = new ConfigurationManager
        {
            ["Utility:Environment"] = "production",
            ["Utility:Rules:Enabled"] = "true",
            [prefix + "Mode"] = "MetaLive",
            [prefix + "WabaId"] = "111111",
            [prefix + "PhoneNumberId"] = "222222",
            [prefix + "GraphVersion"] = "v25.0",
            [prefix + "Live:Account"] = "111111",
            [prefix + "Live:Sender"] = "222222"
        };
        CatalogSettings.Load(config).Sender.Mode.ShouldBe(WhatsAppMode.MetaLive);
        config[key] = value;
        Assert.Throws<InvalidOperationException>(() => CatalogSettings.Load(config))
            .Message.ShouldContain("dedicated sender");
    }

    [Fact]
    public async Task Live_inventory_requires_a_distinct_catalog_token_even_with_dispatch_disabled()
    {
        using var s = new Scenario();
        var sender = s.Settings.Sender;
        sender.Mode = WhatsAppMode.MetaLive;
        sender.AllowedTestSenderId = "";
        sender.AllowedTestRecipient = "";
        sender.Live.Account = sender.WabaId;
        var variable = "CATALOG_" + Guid.NewGuid().ToString("N");
        sender.Live.CatalogTokenVariable = variable;
        try
        {
            Environment.SetEnvironmentVariable(variable, new string('c', 40));
            CatalogClient.CatalogAccess(sender).ShouldBeFalse();
            sender.Live.Sender = sender.PhoneNumberId;
            s.Responses.Enqueue("""{"data":[]}""");
            (await s.Client.SearchAsync("receipt", default)).ShouldBeEmpty();
            foreach (var invalid in new[] { null, "short", new string('c', 32) + " ", sender.Token })
            {
                Environment.SetEnvironmentVariable(variable, invalid);
                var error = await Assert.ThrowsAsync<CatalogError>(() => s.Client.SearchAsync("receipt", default));
                error.Status.ShouldBe(502);
            }
            sender.Live.CatalogTokenVariable = sender.TokenEnvironmentVariable;
            CatalogClient.CatalogAccess(sender).ShouldBeFalse();
            sender.TokenEnvironmentVariable = "";
            CatalogClient.CatalogAccess(sender).ShouldBeTrue();
            s.Requests.Count.ShouldBe(1);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Theory]
    [InlineData("""{"id":null}""", 1)]
    [InlineData("""{"id":"other"}""", 1)]
    [InlineData("""{"id":"upload:bad/path"}""", 1)]
    [InlineData("""{"id":"upload:session"}""", 2)]
    public async Task Invalid_upload_session_or_empty_handle_stops_before_creation(string response, int requests)
    {
        using var s = new Scenario();
        var revision = await s.SetupAsync(CatalogFixtures.Receipt);
        revision.SampleType = "application/pdf";
        revision.Sample = s.Keys.CreateProtector("utility.sample", revision.Id.ToString()).Protect(s.Pdf);
        s.Responses.Enqueue(response);
        s.Responses.Enqueue("""{"h":" "}""");
        var error = await Assert.ThrowsAsync<CatalogError>(() => s.Client.ExecuteAsync(revision, true, default));
        error.Status.ShouldBe(422);
        error.Message.ShouldContain("Sample preparation failed");
        s.Requests.Count.ShouldBe(requests);
    }

    [Theory]
    [InlineData(409, 502)]
    [InlineData(425, 502)]
    [InlineData(403, 422)]
    public async Task Inventory_distinguishes_ambiguous_responses_from_refusals(int status, int expected)
    {
        using var s = new Scenario { NextStatus = (System.Net.HttpStatusCode)status };
        s.Responses.Enqueue("""{"error":{"code":100}}""");
        var error = await Assert.ThrowsAsync<CatalogError>(() => s.Client.SearchAsync("receipt", default));
        error.Status.ShouldBe(expected);
    }
}
