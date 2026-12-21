using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MessageBridge.Infrastructure.Delivery;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.Infrastructure.Reporting;
using MessageBridge.IntegrationTests.Fixtures;
using MessageBridge.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit.Abstractions;

namespace MessageBridge.IntegrationTests;

[Collection(IntegrationTestCollection.Name)]
public sealed class PilotTests(IntegrationEnvironmentFixture fixture, ITestOutputHelper output) : GovernanceFixture
{
    private readonly List<double> _acks = [];

    [Fact]
    public async Task Isolated_two_worker_pilot()
    {
        var count = Environment.GetEnvironmentVariable("MESSAGEBRIDGE_PILOT") == "full" ? 9000 : 20;
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db, "2000");
        var watch = Stopwatch.StartNew();
        var drain = TimeSpan.Zero;
        async Task FeedAsync()
        {
            using var pace = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
            for (var i = 0; i < count; i++)
            {
                await pace.WaitForNextTickAsync();
                await SendAsync(UtilityRouteTests.Link(i % 2 == 0 ? Retail : Garage));
            }
        }
        var feed = FeedAsync();
        using var poll = new PeriodicTimer(TimeSpan.FromMilliseconds(150));
        while (!feed.IsCompleted || await db.Set<WhatsAppDispatch>().AnyAsync(d => d.State == "Queued"))
        {
            await poll.WaitForNextTickAsync();
            var start = watch.Elapsed;
            await Task.WhenAll(DrainAsync(), DrainAsync());
            if (feed.IsCompleted)
            {
                drain = watch.Elapsed - start;
            }
            var receipts = await db.Set<WhatsAppAttempt>().AsNoTracking()
                .Where(a => !db.Set<DeliveryItem>().Any(i => i.Scope == _settings.Scope && i.ProviderId == a.ProviderId))
                .OrderBy(a => a.StartedAt).ToListAsync();
            foreach (var a in receipts)
            {
                await CallbackAsync(db, a.ProviderId!);
            }
            await DeliveryProjection.RunAsync(db, _settings, DateTimeOffset.UtcNow, default);
            db.ChangeTracker.Clear();
            await new ReportJob(db, _settings).RefreshAsync(false, default);
            db.ChangeTracker.Clear();
        }
        await feed;
        await VerifyAsync(db, count, watch, drain);
    }

    private async Task VerifyAsync(MessageBridgeDbContext db, int count, Stopwatch watch, TimeSpan drain)
    {
        var times = await (from d in db.Set<WhatsAppDispatch>()
                           join a in db.Set<WhatsAppAttempt>() on d.Id equals a.DispatchId
                           join r in db.MessageProcessingRecords on d.ProcessingId equals r.Id
                           select a.StartedAt - r.CreatedAt).ToListAsync();
        var p95 = times.Order().ElementAt(count * 95 / 100 - 1).TotalMilliseconds;
        var ack = _acks.Order().ElementAt(count * 95 / 100 - 1);
        output.WriteLine($"Inputs {count}, elapsed {watch.Elapsed}, last drain {drain}, queue p95 {p95} ms, inbox p95 {ack} ms");
        _calls.Count.ShouldBe(count);
        times.Count.ShouldBe(count);
        (await db.Set<ReportRow>().Where(x => !x.Events && x.Until == null).SumAsync(x => x.Delivered)).ShouldBe(count);
        p95.ShouldBeLessThan(5000);
        ack.ShouldBeLessThan(1000);
    }

    private async Task CallbackAsync(MessageBridgeDbContext db, string id)
    {
        var bytes = Encoding.UTF8.GetBytes("""
            {"object":"whatsapp_business_account","entry":[{"id":"123","changes":[{"field":"messages","value":{
            "metadata":{"phone_number_id":"456"},"statuses":[{"status":"delivered","id":"ID","timestamp":"TIME",
            "pricing":{"billable":true}}]}}]}]}
            """.Replace("ID", id, StringComparison.Ordinal)
            .Replace("TIME", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture),
                StringComparison.Ordinal));
        var signature = "sha256=" + Convert.ToHexString(HMACSHA256.HashData("mock"u8, bytes));
        var start = Stopwatch.GetTimestamp();
        CallbackBatch.Verify(bytes, signature, "mock").ShouldBeTrue();
        using var json = JsonDocument.Parse(bytes);
        var items = CallbackBatch.Parse(json.RootElement, _settings, DateTimeOffset.UtcNow);
        await CallbackBatch.StoreVerifiedAsync(db, _settings, json.RootElement, items, default);
        _acks.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
    }
}
