using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.IntegrationTests.Fixtures;
using MessageBridge.IntegrationTests.Persistence;
using MessageBridge.Publisher;
using MessageBridge.Publisher.Requests;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shouldly;
using Xunit.Abstractions;

namespace MessageBridge.IntegrationTests;

[Collection(IntegrationTestCollection.Name)]
public sealed class DeliveryLoadTests(IntegrationEnvironmentFixture fixture, ITestOutputHelper output)
{
    [Fact]
    public async Task Two_workers_reconcile_every_signed_callback_without_duplicate_posts()
    {
        var count = Environment.GetEnvironmentVariable("MB_PHASE3_LOAD") == "full" ? 9000 : 30;
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        var prefix = IntegrationEnvironmentFixture.CreateUniqueTopologyPrefix();
        var connection = db.Database.GetConnectionString()!;
        await using var host = new WebApplicationFactory<WebhookHost>();
        await using var ingress = host.WithWebHostBuilder(builder => ConfigureIngress(builder, connection, prefix));
        using var client = ingress.CreateClient();
        client.BaseAddress = new Uri("https://localhost");
        using var left = new RecordingProvider(client);
        using var right = new RecordingProvider(client);
        Environment.SetEnvironmentVariable(prefix, new string('a', 40));
        Environment.SetEnvironmentVariable(prefix + "_key", new string('b', 40));
        Environment.SetEnvironmentVariable(prefix + "_route", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        try
        {
            using var first = Worker(connection, prefix, left);
            using var second = Worker(connection, prefix, right);
            await first.StartAsync();
            await second.StartAsync();
            try
            {
                var publisher = first.Services.GetRequiredService<IMessageBridgePublisher>();
                var published = await PublishAsync(publisher, count);
                await ReportAsync(db, published, left, right);
                var events = await db.Set<DeliveryEvent>().CountAsync();
                (await fixture.GetQueueDepthAsync(prefix + "-delivery-phase1-test")).ShouldBe(events);
                output.WriteLine($"Broker confirmed {events} events with one claim each.");
            }
            finally
            {
                await Task.WhenAll(first.StopAsync(), second.StopAsync());
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(prefix + "_route", null);
            Environment.SetEnvironmentVariable(prefix, null);
            Environment.SetEnvironmentVariable(prefix + "_key", null);
        }
    }

    private IHost Worker(string connection, string prefix, RecordingProvider provider)
    {
        var builder = new WhatsAppEvidenceTests(fixture).ConfigureHost(connection, prefix, "load", provider);
        builder.Logging.ClearProviders();
        return builder.Build();
    }

    private static void ConfigureIngress(IWebHostBuilder builder, string connection, string prefix)
    {
        foreach (var (key, value) in IntegrationEnvironmentFixture.CreateDatabaseSettings(connection))
        {
            builder.UseSetting(key, value);
        }
        builder.UseSetting("Utility:Environment", prefix);
        builder.UseSetting("Webhook:Secret", "synthetic");
        builder.UseSetting("Webhook:Token", "verify");
        builder.UseSetting("MessageBridge:WhatsApp:Mode", "MetaTest");
        builder.UseSetting("MessageBridge:WhatsApp:WabaId", "987654");
        builder.UseSetting("MessageBridge:WhatsApp:PhoneNumberId", "123456");
    }

    private static async Task<Dictionary<string, DateTimeOffset>> PublishAsync(IMessageBridgePublisher publisher, int count)
    {
        var published = new Dictionary<string, DateTimeOffset>();
        var clock = Stopwatch.StartNew();
        for (var i = 0; i < count; i++)
        {
            await IntegrationEnvironmentFixture.PaceAsync(clock.Elapsed, TimeSpan.FromMilliseconds(i * 100));
            var id = Guid.NewGuid().ToString("N");
            published.Add(id, DateTimeOffset.UtcNow);
            var result = await publisher.PublishWhatsAppMessageAsync(new SendWhatsAppMessageRequest
            {
                PhoneNumber = "+14155552671",
                MessageId = id,
                TemplateId = "hello_world"
            });
            result.IsError.ShouldBeFalse();
        }
        return published;
    }

    private async Task ReportAsync(MessageBridgeDbContext db, Dictionary<string, DateTimeOffset> published,
        RecordingProvider first, RecordingProvider second)
    {
        var drain = Stopwatch.StartNew();
        await IntegrationEnvironmentFixture.PollUntilReadyAsync(async () =>
            await db.Set<DeliveryView>().CountAsync(v => v.State == "Delivered" && !v.Conflict) == published.Count &&
            await db.Set<DeliveryEvent>().Select(e => e.DispatchId).Distinct().CountAsync() == published.Count &&
            !await db.Set<DeliveryEvent>().AnyAsync(e => e.Published == null)
                ? "reconciled" : null);
        drain.Stop();
        (await db.Set<DeliveryEvent>().AnyAsync(e => e.Tries != 1)).ShouldBeFalse();
        var starts = await (from a in db.Set<WhatsAppAttempt>()
                            join d in db.Set<WhatsAppDispatch>() on a.DispatchId equals d.Id
                            join r in db.MessageProcessingRecords on d.ProcessingId equals r.Id
                            select new { r.MessageId, a.StartedAt, a.Result }).ToListAsync();
        starts.Count.ShouldBe(published.Count);
        starts.Select(x => x.MessageId).Distinct().Count().ShouldBe(published.Count);
        starts.All(a => a.Result == "Accepted").ShouldBeTrue();
        var acknowledgements = first.Times.Concat(second.Times).Order().ToArray();
        acknowledgements.Length.ShouldBe(published.Count);
        first.Times.IsEmpty.ShouldBeFalse();
        second.Times.IsEmpty.ShouldBeFalse();
        var waits = starts.Select(x => (x.StartedAt - published[x.MessageId]).TotalMilliseconds).Order().ToArray();
        var index = (int)Math.Ceiling(published.Count * 0.95) - 1;
        output.WriteLine($"Delivered {published.Count}, worker calls {first.Times.Count}/{second.Times.Count}");
        output.WriteLine($"p95 callback {acknowledgements[index]:F1} ms, p95 queue to attempt {waits[index]:F1} ms");
        output.WriteLine($"Publish span {(published.Values.Max() - published.Values.Min()).TotalSeconds:F1} s, drain {drain.Elapsed}");
        acknowledgements[index].ShouldBeLessThan(1000);
        waits[index].ShouldBeLessThan(5000);
    }

    private sealed class RecordingProvider(HttpClient client) : HttpMessageHandler
    {
        internal ConcurrentBag<double> Times { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var opaque = json.RootElement.GetProperty("biz_opaque_callback_data").GetString();
            var id = "wamid." + opaque;
            var time = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var body = $$$"""
                {"object":"whatsapp_business_account","entry":[{"id":"987654","changes":[{"field":"messages","value":{
                "metadata":{"phone_number_id":"123456"},"statuses":[{"status":"delivered","id":"{{{id}}}",
                "timestamp":"{{{time}}}","biz_opaque_callback_data":"{{{opaque}}}"}]}}]}]}
                """;
            using var content = new StringContent(body);
            var hash = HMACSHA256.HashData("synthetic"u8, Encoding.UTF8.GetBytes(body));
            content.Headers.Add("X-Hub-Signature-256", "sha256=" + Convert.ToHexString(hash));
            var start = Stopwatch.GetTimestamp();
            using var result = await client.PostAsync("/webhooks/whatsapp", content, cancellationToken);
            result.EnsureSuccessStatusCode();
            Times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { messages = new[] { new { id } } }))
            };
        }
    }
}
