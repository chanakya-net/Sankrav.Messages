using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Delivery;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.Infrastructure.Providers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace MessageBridge.Infrastructure.Tests.Utility;

public sealed class ControlTests
{
    [Fact]
    public void Worker_rejects_incomplete_binding_or_reused_secret()
    {
        using var s = new Scenario();
        var config = s.Settings;
        void Invalid(string prefix = "local") =>
            Assert.Throws<InvalidOperationException>(() => UtilityRoutes.Configure(null!, null!, config, prefix));
        Invalid("");
        var key = s.Binding.KeyVariable;
        s.Binding.KeyVariable = "";
        Invalid();
        s.Binding.KeyVariable = "missing-" + Guid.NewGuid().ToString("N");
        Invalid();
        s.Binding.KeyVariable = config.Sender.DigestKeyEnvironmentVariable;
        Invalid();
        s.Binding.KeyVariable = key;
        config.Sender.Mode = WhatsAppMode.Disabled;
        Invalid();
        config.Sender.Mode = WhatsAppMode.Simulated;
        config.Sender.DigestKeyEnvironmentVariable = "";
        Invalid();
        config.Bindings = new Dictionary<string, Binding> { ["!"] = new() };
        Invalid();
    }

    [Fact]
    public async Task Supplier_loss_and_final_checks_do_not_cross_submission_boundary()
    {
        var draft = CatalogFixtures.Receipt with { Variant = "Attachment" };
        foreach (var reason in new[] { "bad-policy", "changed", "expiry", "expired-media", "expired-lease", "missing-media" })
        {
            using var s = new Scenario();
            await s.SetupAsync(draft);
            await s.Catalog.RegisterAsync("retail", s.File());
            s.Responses.Enqueue(reason == "missing-media" ? "{}" : """{"id":"1234"}""");
            s.DuringRead = async () =>
            {
                var dispatch = await s.Db.Set<WhatsAppDispatch>().SingleAsync();
                var past = DateTimeOffset.UtcNow.AddHours(-1);
                if (reason == "bad-policy")
                {
                    s.Settings.Sender.AllowedTestRecipient = "+12025550199";
                }
                if (reason == "changed")
                {
                    dispatch.ObjectVersion = "other";
                }
                if (reason == "expiry")
                {
                    dispatch.ExpiresAt = past;
                }
                if (reason == "expired-media")
                {
                    (await s.Db.Set<MediaPreparation>().SingleAsync()).Expires = past;
                }
                if (reason == "expired-lease")
                {
                    dispatch.PrepareUntil = past;
                }
                await s.Db.SaveChangesAsync();
            };
            (await s.SendAsync(Scenario.Request(draft))).ShouldNotBe("Accepted");
            s.Requests.Count.ShouldBe(1);
            (await s.Db.Set<WhatsAppAttempt>().CountAsync()).ShouldBe(0);
        }
    }

    [Fact]
    public async Task Preparation_sweeper_cleans_only_unused_uploads()
    {
        using var s = new Scenario(true);
        var draft = CatalogFixtures.Receipt with { Variant = "Attachment" };
        await s.SetupAsync(draft);
        await s.Catalog.RegisterAsync("retail", s.File());
        (await s.SendAsync(Scenario.Request(draft))).ShouldBe("Simulated");
        s.Binding.Policy = "DenyFinal";
        (await s.SendAsync(Scenario.Request(draft))).ShouldBe("SubmissionBlocked");
        await SweepAsync(s);
        var states = await s.Db.Set<MediaPreparation>().Select(m => m.State).ToListAsync();
        states.ShouldContain("Used");
        states.ShouldContain("Deleted");
        s.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task Failed_deletes_cannot_hide_other_receipts_and_are_retried_individually()
    {
        using var s = new Scenario();
        var draft = CatalogFixtures.Receipt with { Variant = "Attachment" };
        await s.SetupAsync(draft);
        await s.Catalog.RegisterAsync("retail", s.File());
        s.Binding.Policy = "DenyFinal";
        s.Responses.Enqueue("""{"id":"1234"}""");
        (await s.SendAsync(Scenario.Request(draft))).ShouldBe("SubmissionBlocked");
        var receipts = s.Db.Set<MediaPreparation>();
        var original = await receipts.SingleAsync();
        for (var i = 0; i < 101; i++)
        {
            receipts.Add(new MediaPreparation
            {
                DispatchId = original.DispatchId,
                Digest = original.Digest,
                Sender = original.Sender,
                MediaId = (2000 + i).ToString(System.Globalization.CultureInfo.InvariantCulture),
                State = "Cleanup"
            });
            s.Responses.Enqueue(i == 0 ? "timeout" : "outage");
        }
        await s.Db.SaveChangesAsync();
        s.Responses.Enqueue("not-found");
        await SweepAsync(s);
        (await receipts.CountAsync(m => m.State == "Deleted")).ShouldBe(1);
        var deleted = await receipts.SingleAsync(m => m.State == "Deleted");
        s.Requests.Clear();
        for (var i = 0; i < 101; i++)
        {
            s.Responses.Enqueue("{}");
        }
        await SweepAsync(s);
        (await receipts.CountAsync(m => m.State == "Deleted")).ShouldBe(102);
        s.Requests.Count.ShouldBe(101);
        s.Requests.Any(x => x.EndsWith("/" + deleted.MediaId + " ", StringComparison.Ordinal)).ShouldBeFalse();
    }

    private static async Task SweepAsync(Scenario s)
    {
        var services = new ServiceCollection();
        services.AddSingleton(s.Db);
        services.AddSingleton(s.Catalog);
        services.AddSingleton(s.Media);
        await using var provider = services.BuildServiceProvider();
        using var sweep = new PreparationSweep(provider.GetRequiredService<IServiceScopeFactory>(), s.Settings,
            NullLogger<PreparationSweep>.Instance);
        await sweep.SweepAsync(default);
    }
}
