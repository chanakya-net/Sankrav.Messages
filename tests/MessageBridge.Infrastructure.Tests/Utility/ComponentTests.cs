using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using MessageBridge.Application.Templates;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Delivery;
using MessageBridge.Infrastructure.Providers;
using Microsoft.Extensions.Configuration;
using Shouldly;

namespace MessageBridge.Infrastructure.Tests.Utility;

public sealed class ComponentTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Submitted_schema_must_match_inventory(bool named)
    {
        var name = named ? "merchant" : "1";
        var field = new Variable(name, "Text", 64, "Demo");
        var d = CatalogFixtures.Receipt with
        {
            Named = named,
            Body = "Sankrav · {{" + name + "}}",
            BodyFields = [field],
            Header = "Receipt {{" + name + "}}",
            HeaderFields = [field],
            Footer = "Thank you",
            Buttons = [new(0, "URL", "Open", "https://retail.example.com/invoices/", "token", 100),
                new(1, "QUICK_REPLY", "Done", "", "ack", 12)]
        };
        using var s = new Scenario();
        var r = await s.SetupAsync(d);
        var observed = CatalogFixtures.Observe(r);
        ProviderSchema.Matches(r, observed).ShouldBeTrue();
        ProviderSchema.Matches(r, observed with { Format = "UNSUPPORTED" }).ShouldBeFalse();
        ProviderSchema.Matches(r, observed with { Components = default }).ShouldBeFalse();
        var json = observed.Components.GetRawText();
        json.ShouldContain(named ? "header_text_named_params" : "header_text");
        json.ShouldContain(named ? "body_text_named_params" : "body_text");
        foreach (var token in new[] { "HEADER", "TEXT", "Sankrav", "url", "buttons", "https://retail", "QUICK_REPLY", "text" })
        {
            var other = JsonSerializer.Deserialize<JsonElement>(json.Replace(token, "changed", StringComparison.Ordinal));
            ProviderSchema.Matches(r, observed with { Components = other }).ShouldBeFalse();
        }
        r.Draft = d with { Header = "", HeaderFields = [], Body = "Receipt", BodyFields = [], Buttons = [] };
        ProviderSchema.Matches(r, observed).ShouldBeFalse();
        var empty = JsonSerializer.Serialize(Components.Build(r, new Inputs([], [], [], null), null, null));
        empty.ShouldNotContain("components");
    }

    [Fact]
    public async Task Provider_configuration_and_creation_fail_closed()
    {
        using var s = new Scenario();
        var r = await s.SetupAsync(CatalogFixtures.Receipt);
        await Assert.ThrowsAsync<CatalogError>(() => s.Client.SearchAsync("bad name", default));
        s.Settings.ProviderWrites = false;
        await Assert.ThrowsAsync<CatalogError>(() => s.Client.ExecuteAsync(r, true, default));
        s.Settings.ProviderWrites = true;
        s.Responses.Enqueue("""{"data":[]}""");
        (await s.Client.ExecuteAsync(r, false, default)).ShouldBeNull();
        s.Responses.Enqueue("""{"data":[{"components":[]}]}""");
        (await s.Client.SearchAsync("sample", default)).Single().Reason.ShouldBeNull();
        s.Settings.Sender.Mode = WhatsAppMode.Disabled;
        await Assert.ThrowsAsync<CatalogError>(() => s.Client.SearchAsync("sample", default));
        s.Settings.Sender.Mode = WhatsAppMode.MetaTest;
        s.Settings.Sender.GraphVersion = "unknown";
        await Assert.ThrowsAsync<CatalogError>(() => s.Client.SearchAsync("sample", default));
        r.Sample = [];
        foreach (var id in new[] { "", "unsafe" })
        {
            s.Settings.MetaAppId = id;
            await Assert.ThrowsAsync<CatalogError>(() => s.Client.ExecuteAsync(r, true, default));
        }
    }

    [Fact]
    public async Task Catalog_rejects_unknown_mappings_and_invalid_versions()
    {
        using var s = new Scenario(true);
        var repo = s.Catalog;
        var d = CatalogFixtures.Receipt;
        await CatalogFixtures.SeedAsync(s.Db, s.Settings);
        await CatalogFixtures.SeedAsync(s.Db, s.Settings);
        var r = (await repo.Revisions.ToListAsync()).First(x => x.Key == d.Key && x.Locale == d.Locale && x.Variant == d.Variant);
        await Assert.ThrowsAsync<CatalogError>(() => repo.FindAsync(Guid.NewGuid()));
        await Assert.ThrowsAsync<CatalogError>(() => repo.SaveAsync(new(d with { Locale = "xx" }), "alpha", s.Keys, d.Key));
        await Assert.ThrowsAsync<CatalogError>(() => repo.SaveAsync(new(d with { Proposed = ["other"] }), "alpha", s.Keys, d.Key));
        await Assert.ThrowsAsync<CatalogError>(() => repo.QueueAsync(r.Id, 1, false, "alpha"));
        await Assert.ThrowsAsync<CatalogError>(() => repo.PublishAsync("missing", r.Key, r.Locale, Scenario.Change(r), "alpha"));
        foreach (var reason in new[] { "", new string('x', 161), "bad\nreason" })
        {
            var change = Scenario.Change(r) with { Reason = reason };
            await Assert.ThrowsAsync<CatalogError>(() => repo.PublishAsync("garage", r.Key, r.Locale, change, "alpha"));
        }
        await repo.QueueAsync(r.Id, 1, true, "alpha");
        await repo.StopAsync(r.Id, 2, "alpha", "blocked", true);
        await repo.ProcessAsync(s.Client, default);
        (await repo.Operations.SingleAsync()).State.ShouldBe("Stopped");
        s.Settings.Environment = "elsewhere";
        await Assert.ThrowsAsync<CatalogError>(() => CatalogFixtures.SeedAsync(s.Db, s.Settings));
    }

    [Fact]
    public void Invalid_limits_are_rejected()
    {
        foreach (var (key, value) in new[] { ("SyncMinutes", "0"), ("FreshMinutes", "15"), ("FreshMinutes", "1500"), ("MaxBytes", "0") })
        {
            using var config = new ConfigurationManager { ["Utility:" + key] = value };
            Assert.Throws<InvalidOperationException>(() => CatalogSettings.Load(config));
        }
    }
}
