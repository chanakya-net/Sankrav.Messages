using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Governance;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace MessageBridge.Admin.Tests;

public sealed class ApplicationPricingTests
{
    private const string Path = "/v1/applications/alerts/";
    private static readonly ApplicationPricing Prices = new(0.2m, 0.1357m, 1.0185m, 100m);
    private static ApplicationEdit Edit => new("Notifications", "Service alerts", true, "Connect service") { Pricing = Prices };

    private sealed class Wrapper : IApplicationProtector
    {
        public string Master => "unit";
        public Task<byte[]> WrapAsync(byte[] material, CancellationToken ct) => Task.FromResult(SHA256.HashData(material));
        public Task<byte[]> UnwrapAsync(string master, byte[] ciphertext, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Onboarding_requires_valid_prices_and_later_edits_can_change_or_keep_them()
    {
        await using var host = new AdminHost { Protector = new Wrapper() };
        await host.SeedAsync();
        using var browser = host.Browser();
        await AdminHost.SignInAsync(browser, "alpha");
        async Task<JsonElement> RegistryAsync() => await browser.GetFromJsonAsync<JsonElement>("/v1/applications");
        foreach (var bad in new[] { Edit with { Pricing = null }, Edit with { Pricing = Prices with { Utility = 0.1356m } } })
        {
            using var refused = await browser.PostAsJsonAsync(Path + "create", bad);
            refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        }
        (await RegistryAsync()).ToString().ShouldNotContain("alerts");
        (await browser.PostAsJsonAsync(Path + "create", Edit)).EnsureSuccessStatusCode();
        var registry = await RegistryAsync();
        var product = registry.GetProperty("products").EnumerateArray().Single(p => p.GetProperty("applicationId").GetString() == "alerts");
        product.GetProperty("pricing").GetProperty("utilityPrice").GetDecimal().ShouldBe(0.2m);
        registry.GetProperty("products").EnumerateArray().First(p => p.GetProperty("applicationId").GetString() == "retail")
            .GetProperty("pricing").ValueKind.ShouldBe(JsonValueKind.Null);
        registry.GetProperty("balances").EnumerateArray().Single().GetProperty("limit").GetDecimal().ShouldBe(100m);
        var keep = Edit with { Version = 1, SettingsVersion = 1, Pricing = null };
        (await browser.PostAsJsonAsync(Path + "edit", keep)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var raise = keep with { SettingsVersion = 2, Pricing = Prices with { Utility = 0.3m, MonthlyBalance = null } };
        (await browser.PostAsJsonAsync(Path + "edit", raise)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await RegistryAsync()).ToString().ShouldContain("0.3");
        (await browser.GetStringAsync(Path + "activity")).ShouldContain("Prices INR: Utility 0.30, OTP 0.1357, Marketing 1.0185");
    }

    [Fact]
    public async Task Pricing_can_be_turned_on_for_an_existing_application_but_not_removed()
    {
        await using var host = new AdminHost { Protector = new Wrapper() };
        await host.SeedAsync();
        using var browser = host.Browser();
        await AdminHost.SignInAsync(browser, "alpha");
        (await browser.PostAsJsonAsync(Path + "create", Edit)).EnsureSuccessStatusCode();
        await host.UpdateAsync(async db =>
        {
            var product = await db.Set<Product>().SingleAsync(p => p.ApplicationId == "alerts");
            (product.UtilityPrice, product.AuthenticationPrice, product.MarketingPrice) = (null, null, null);
            db.RemoveRange(await db.Set<Posting>().ToListAsync());
            db.RemoveRange(await db.Set<Allocation>().ToListAsync());
        });
        async Task<JsonElement> PricingAsync() => (await browser.GetFromJsonAsync<JsonElement>("/v1/applications")).GetProperty("products")
            .EnumerateArray().Single(p => p.GetProperty("applicationId").GetString() == "alerts").GetProperty("pricing");
        var edit = Edit with { Version = 1, SettingsVersion = 1, Pricing = null };
        (await browser.PostAsJsonAsync(Path + "edit", edit)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await PricingAsync()).ValueKind.ShouldBe(JsonValueKind.Null);
        edit = edit with { SettingsVersion = 2, Pricing = Prices with { MonthlyBalance = null } };
        (await browser.PostAsJsonAsync(Path + "edit", edit)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await browser.PostAsJsonAsync(Path + "edit", edit with { Pricing = Prices })).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        edit = edit with { SettingsVersion = 3, Pricing = null };
        (await browser.PostAsJsonAsync(Path + "edit", edit)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await PricingAsync()).GetProperty("utilityPrice").GetDecimal().ShouldBe(0.2m);
    }

    [Fact]
    public async Task Administrators_maintain_meta_rates_and_the_minimum_follows_them()
    {
        await using var host = new AdminHost { Protector = new Wrapper() };
        await host.SeedAsync();
        using var browser = host.Browser();
        const string path = "/v1/meta-rates";
        (await browser.GetAsync(path)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        await AdminHost.SignInAsync(browser, "alpha");
        (await browser.GetStringAsync("/v1/audit")).ShouldContain("Denied read");
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.AddMinutes(330).Date);
        var rise = new MetaRateEdit("Utility", 0.2m, 18, today, "New rate card");
        (await browser.PostAsJsonAsync(path, rise with { Price = 0 })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await browser.PostAsJsonAsync(path, rise)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var rates = await browser.GetFromJsonAsync<JsonElement>(path);
        var utility = rates.GetProperty("current").EnumerateArray().Single(r => r.GetProperty("category").GetString() == "Utility");
        utility.GetProperty("minimum").GetDecimal().ShouldBe(0.236m);
        rates.GetProperty("history").GetArrayLength().ShouldBe(1);
        using var refused = await browser.PostAsJsonAsync(Path + "create", Edit);
        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString().ShouldNotBeNull().ShouldContain("0.2360");
    }
}
