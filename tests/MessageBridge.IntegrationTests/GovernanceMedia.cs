using System.Security.Cryptography;
using MessageBridge.Contracts.V2;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Delivery;
using MessageBridge.Infrastructure.Governance;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.IntegrationTests.Fixtures;
using MessageBridge.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace MessageBridge.IntegrationTests;

[Collection(IntegrationTestCollection.Name)]
public sealed class GovernanceTestsMedia(IntegrationEnvironmentFixture fixture) : GovernanceFixture
{
    private sealed class Store(byte[] data, Func<Task> beforeUpload) : IPrivateFiles
    {
        internal int Reads { get; private set; }

        public async Task<byte[]> ReadAsync(RegisteredFile file, CancellationToken token)
        {
            Reads++;
            await beforeUpload();
            return data;
        }
    }

    private async Task<byte[]> PrepareDocumentAsync(MessageBridgeDbContext db)
    {
        var catalog = new TemplateCatalog(db, _settings);
        var revision = await catalog.Revisions.SingleAsync(r => r.Variant == "Attachment" && r.Key == "invoice_ready");
        revision.Status = "Approved";
        revision.Category = "UTILITY";
        revision.Observed = DateTimeOffset.UtcNow;
        revision.ProviderId = "synthetic-media";
        await db.SaveChangesAsync();
        var publish = new Decision(revision.Id, "Attachment", 0, "Publish", "synthetic", null);
        await catalog.PublishAsync(Retail, revision.Key, revision.Locale, publish, "beta");
        using var stream = GetType().Assembly.GetManifestResourceStream("invoice.pdf")!;
        var bytes = new byte[stream.Length];
        await stream.ReadExactlyAsync(bytes);
        await catalog.RegisterAsync(Retail, new FileRegistration("shop-demo", "bill", "version", "application/pdf",
            bytes.Length, "invoice.pdf", Convert.ToHexString(SHA256.HashData(bytes)), _now.AddHours(1), true));
        db.ChangeTracker.Clear();
        return bytes;
    }

    [Theory]
    [InlineData("budget", "BudgetExceeded", 0)]
    [InlineData("tenant", "DocumentDenied", 0)]
    [InlineData("stop", "Suppressed", 1)]
    [InlineData("competing", "BudgetExceeded", 1)]
    [InlineData("pricing", "PricingUnavailable", 1)]
    [InlineData("withdraw", "TemplateNotAssigned", 1)]
    public async Task Document_preflight_and_final_checks_protect_both_network_boundaries(string scenario, string reason, int reads)
    {
        await using var database = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = database.DbContext;
        await SetupAsync(db, scenario == "budget" ? "0" : "0.115");
        var bytes = await PrepareDocumentAsync(db);
        var store = new Store(bytes, () => DuringUploadAsync(db, scenario));
        Files = store;
        var command = UtilityRouteTests.Link(Retail);
        command.Document = new Document { DeliveryMode = "Attachment", ObjectRef = "bill" };
        if (scenario == "tenant")
        {
            command.TenantId = "shop-other";
        }
        await SendAsync(command);
        await DrainAsync();
        store.Reads.ShouldBe(reads);
        _calls.ShouldBeEmpty();
        (await db.Set<WhatsAppDispatch>().SingleAsync()).Reason.ShouldBe(reason);
        (await db.Set<Coverage>().CountAsync()).ShouldBe(0);
        (await db.Set<ReadyWork>().AnyAsync()).ShouldBe(reason is "BudgetExceeded" or "PricingUnavailable");
        if (reads > 0)
        {
            (await db.Set<MediaPreparation>().SingleAsync()).State.ShouldBe("Cleanup");
        }
        if (scenario == "competing")
        {
            await ReviewUploadAsync(db, bytes);
        }
    }

    private async Task DuringUploadAsync(MessageBridgeDbContext db, string scenario)
    {
        if (scenario == "stop")
        {
            await new ContactPolicy(db, _settings).UpdateAsync(Retail, Grant() with { Kind = "Withdraw" });
        }
        if (scenario == "pricing")
        {
            _settings.Rules.Rates = [];
        }
        if (scenario == "competing")
        {
            var edit = Budget("0.115") with { Kind = "Charge", ExpectedVersion = 1 };
            await new Accounts(db, _settings).ChangeAsync(Retail, edit, "finance");
        }
        if (scenario == "withdraw")
        {
            await new TemplateCatalog(db, _settings).Grants.Where(g => g.ApplicationId == Retail)
                .ExecuteUpdateAsync(u => u.SetProperty(g => g.Epoch, g => g.Epoch + 1));
        }
    }

    private async Task ReviewUploadAsync(MessageBridgeDbContext db, byte[] bytes)
    {
        var accounts = new Accounts(db, _settings);
        await accounts.ChangeAsync(Retail, Budget("1") with { Kind = "Credit", ExpectedVersion = 2 }, "operator");
        var id = (await db.Set<WhatsAppDispatch>().SingleAsync()).Id;
        await accounts.ReviewAsync(Retail, id, "operator", "Funded");
        var fresh = new Store(bytes, () => Task.CompletedTask);
        Files = fresh;
        await DrainAsync();
        fresh.Reads.ShouldBe(1);
        (await db.Set<ReadyWork>().AnyAsync()).ShouldBeFalse();
        _calls.Count.ShouldBe(1);
        (await db.Set<MediaPreparation>().CountAsync(m => m.State == "Retired")).ShouldBe(1);
    }
}
