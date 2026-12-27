using System.Net;
using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.IntegrationTests.Fixtures;
using MessageBridge.IntegrationTests.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.IntegrationTests;

[Collection(IntegrationTestCollection.Name)]
public sealed class WebhookHostTests(IntegrationEnvironmentFixture fixture)
{
    private const string Path = "/webhooks/whatsapp";
    private const string Batch = """
        {"object":"whatsapp_business_account","entry":[{"id":"123456","changes":[{"field":"messages","value":{
            "metadata":{"phone_number_id":"654321"},"statuses":[{"status":"read","id":"msg","timestamp":"100"}]}}]}]}
        """;

    [Theory]
    [InlineData("", "verify", "123456", "654321", "MetaTest")]
    [InlineData("secret", "", "123456", "654321", "MetaTest")]
    [InlineData("same", "same", "123456", "654321", "MetaTest")]
    [InlineData("secret", "verify", "", "654321", "MetaTest")]
    [InlineData("secret", "verify", "123456", "", "MetaTest")]
    [InlineData("secret", "verify", "123456", "654321", "Simulated")]
    public async Task Invalid_callback_configuration_prevents_startup(string secret, string token, string account,
        string phone, string mode)
    {
        await using var host = new WebApplicationFactory<WebhookHost>();
        await using var factory = host.WithWebHostBuilder(b =>
        {
            b.UseSetting("Webhook:Token", token);
            b.UseSetting("Webhook:Secret", secret);
            b.UseSetting("MessageBridge:WhatsApp:Mode", mode);
            b.UseSetting("MessageBridge:WhatsApp:WabaId", account);
            b.UseSetting("MessageBridge:WhatsApp:PhoneNumberId", phone);
        });
        Action start = () => factory.CreateClient();
        start.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task Callback_limit_is_shared_across_client_addresses()
    {
        await using var host = new WebApplicationFactory<WebhookHost>();
        await using var factory = host.WithWebHostBuilder(b =>
        {
            b.UseSetting("Webhook:Token", "verify");
            b.UseSetting("Webhook:Secret", "synthetic");
            b.UseSetting("Webhook:LocalHttp", "true");
            b.UseSetting("Webhook:RateWindowSeconds", "60");
            b.UseSetting("MessageBridge:WhatsApp:Mode", "MetaTest");
            b.UseSetting("MessageBridge:WhatsApp:WabaId", "123456");
            b.UseSetting("MessageBridge:WhatsApp:PhoneNumberId", "654321");
        });
        var responses = new List<int>();
        for (var i = 1; i <= 41; i++)
        {
            var response = await factory.Server.SendAsync(context =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse($"198.51.100.{i}");
                context.Request.Method = "GET";
                context.Request.Path = Path;
                context.Request.QueryString = new("?hub.mode=subscribe&hub.challenge=ok&hub.verify_token=verify");
            });
            responses.Add(response.Response.StatusCode);
        }
        responses.Take(40).Should().OnlyContain(code => code == 200);
        responses[40].Should().Be(429);
    }

    [Fact]
    public async Task Forwarding_requires_one_trusted_peer_and_one_https_client_and_keeps_probes_private()
    {
        await using var host = new WebApplicationFactory<WebhookHost>();
        await using var factory = host.WithWebHostBuilder(b =>
        {
            b.UseSetting("Webhook:Token", "verify");
            b.UseSetting("Webhook:Secret", "synthetic");
            b.UseSetting("MessageBridge:WhatsApp:Mode", "MetaTest");
            b.UseSetting("MessageBridge:WhatsApp:WabaId", "123456");
            b.UseSetting("MessageBridge:WhatsApp:PhoneNumberId", "654321");
            b.UseSetting("Webhook:TrustedProxies:0", "192.0.2.1");
            b.UseSetting("Webhook:TrustedProxies:1", "198.51.100.0/28");
            b.UseSetting("Webhook:TrustedProxies:2", "2001:db8:1::/64");
            b.UseSetting("Webhook:ProbePort", "9091");
            b.UseSetting("Webhook:RateWindowSeconds", "60");
        });
        async Task<int> Request(string client, string peer = "192.0.2.1", string protocol = "https", int port = 8080)
        {
            var result = await factory.Server.SendAsync(context =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
                context.Connection.LocalPort = port;
                context.Request.Method = "GET";
                context.Request.Path = port == 8080 ? Path : "/health/live";
                context.Request.QueryString = new("?hub.mode=subscribe&hub.challenge=ok&hub.verify_token=verify");
                context.Request.Headers["X-Forwarded-Proto"] = protocol;
                context.Request.Headers["X-Forwarded-For"] = client;
            });
            return result.Response.StatusCode;
        }
        var responses = new HashSet<int>();
        using var listener = Listen(responses, _ => { });
        (await Request("192.0.2.2", "192.0.2.3")).Should().Be(404);
        (await Request("192.0.2.2", protocol: "http")).Should().Be(404);
        (await Request("192.0.2.2, 192.0.2.3")).Should().Be(404);
        responses.Should().Equal(404);
        responses.Clear();
        (await Request("192.0.2.2", port: 8091)).Should().Be(404);
        (await Request("192.0.2.2", port: 9091)).Should().Be(200);
        responses.Should().BeEmpty();
        (await Request("192.0.2.2", "198.51.100.14")).Should().Be(200);
        (await Request("192.0.2.2", "::ffff:198.51.100.14")).Should().Be(200);
        (await Request("192.0.2.2", "198.51.100.16")).Should().Be(404);
        (await Request("192.0.2.2", "2001:db8:1::1")).Should().Be(200);
        (await Request("192.0.2.2", "2001:db8:2::1")).Should().Be(404);
        (await Request("192.0.2.2", "::ffff:192.0.2.1")).Should().Be(200);
        for (var i = 1; i <= 20; i++)
        {
            (await Request($"2001:db8::{i}")).Should().Be(200);
        }
        (await Request("2001:db8::21")).Should().Be(429);
        (await Request("2001:db8:0:1::1")).Should().Be(200);
    }

    [Fact]
    public async Task Challenge_signature_commit_duplicate_quarantine_and_outage()
    {
        await using var database = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = database.DbContext;
        var config = IntegrationEnvironmentFixture.CreateDatabaseSettings(db.Database.GetConnectionString()!);
        await using var host = new WebApplicationFactory<WebhookHost>();
        await using var factory = host.WithWebHostBuilder(b =>
        {
            foreach (var (key, value) in config)
            {
                b.UseSetting(key, value);
            }
            b.UseSetting("Webhook:Token", "verify");
            b.UseSetting("Webhook:Secret", "synthetic");
            b.UseSetting("MessageBridge:WhatsApp:Mode", "MetaTest");
            b.UseSetting("MessageBridge:WhatsApp:WabaId", "123456");
            b.UseSetting("MessageBridge:WhatsApp:PhoneNumberId", "654321");
        });
        var responses = new HashSet<int>();
        long quarantined = 0;
        using var listener = Listen(responses, value => quarantined += value);
        using var client = factory.CreateClient();
        client.BaseAddress = new Uri("https://localhost");
        (await client.GetAsync("/health/ready")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetAsync("http://localhost" + Path)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Probe(factory, Path)).Should().Be(HttpStatusCode.NotFound);
        const string query = Path + "?hub.mode=subscribe&hub.challenge=ok&hub.verify_token=";
        (await client.GetStringAsync(query + "verify")).Should().Be("ok");
        (await client.GetAsync(query + "wrong")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync(Path)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync(query + "verify&hub.challenge=other")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync(query + "verify&hub.verify_token=verify")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync(Path + "?hub.mode=subscribe&hub.challenge=")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Probe(factory, "/health/ready")).Should().Be(HttpStatusCode.OK);
        await AssertInvalidStreamsAsync(client);
        await AssertReadErrorsAsync(factory);
        (await PostAsync(client, Batch, true)).Should().Be(HttpStatusCode.Forbidden);
        (await PostAsync(client, "{")).Should().Be(HttpStatusCode.BadRequest);
        (await PostAsync(client, new string('x', 1048577))).Should().Be(HttpStatusCode.RequestEntityTooLarge);
        (await PostAsync(client, Batch)).Should().Be(HttpStatusCode.OK);
        (await PostAsync(client, Batch)).Should().Be(HttpStatusCode.OK);
        (await db.Set<DeliveryItem>().SingleAsync()).Kind.Should().Be("read");
        (await PostAsync(client, Batch.Replace("123456", "999999", StringComparison.Ordinal))).Should().Be(HttpStatusCode.OK);
        (await db.Set<DeliveryItem>().CountAsync(i => i.Match == "Quarantined")).Should().Be(1);
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE delivery_inbox RENAME TO offline_inbox");
        (await PostAsync(client, Batch)).Should().Be(HttpStatusCode.ServiceUnavailable);
        (await Probe(factory, "/health/ready")).Should().Be(HttpStatusCode.ServiceUnavailable);
        (await Probe(factory, "/health/live")).Should().Be(HttpStatusCode.OK);
        quarantined.Should().Be(1);
        responses.Should().Contain([200, 400, 403, 413, 503]);
    }

    private static async Task<HttpStatusCode> Probe(WebApplicationFactory<WebhookHost> factory, string path)
    {
        var result = await factory.Server.SendAsync(context =>
        {
            context.Connection.LocalPort = 8091;
            context.Request.Method = "GET";
            context.Request.Path = path;
        });
        return (HttpStatusCode)result.Response.StatusCode;
    }

    private static MeterListener Listen(HashSet<int> responses, Action<long> count)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (i, l) =>
        {
            if (i.Meter.Name == "MessageBridge.Webhooks")
            {
                l.EnableMeasurementEvents(i);
            }
        };
        listener.SetMeasurementEventCallback<long>((i, value, tags, _) =>
        {
            if (i.Name == "webhook.quarantined")
            {
                count(value);
            }
            if (i.Name == "webhook.responses" && tags.Length == 1 && tags[0].Value is int status)
            {
                responses.Add(status);
            }
        });
        listener.Start();
        return listener;
    }

    private sealed class BrokenBody(Exception error) : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(error);
    }

    private static async Task AssertReadErrorsAsync(WebApplicationFactory<WebhookHost> host)
    {
        async Task<int> Receive(Exception error)
        {
            using var body = new BrokenBody(error);
            var response = await host.Server.SendAsync(context =>
            {
                context.Request.Scheme = "https";
                context.Connection.RemoteIpAddress = IPAddress.Loopback;
                context.Request.Method = "POST";
                context.Request.Path = Path;
                context.Request.Headers["X-Hub-Signature-256"] = "sha256=" + new string('0', 64);
                context.Request.Body = body;
            });
            return response.Response.StatusCode;
        }
        (await Receive(new IOException("synthetic"))).Should().Be(503);
        (await Receive(new Microsoft.AspNetCore.Http.BadHttpRequestException("synthetic", 413))).Should().Be(413);
    }

    private static async Task AssertInvalidStreamsAsync(HttpClient client)
    {
        var longChallenge = Path + "?hub.mode=subscribe&hub.verify_token=verify&hub.challenge=" + new string('x', 257);
        using var rejected = await client.GetAsync(longChallenge);
        rejected.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        rejected.Headers.CacheControl!.NoStore.Should().BeTrue();
        rejected.Headers.GetValues("X-Content-Type-Options").Single().Should().Be("nosniff");
        const string header = "X-Hub-Signature-256";
        var signature = "sha256=" + new string('0', 64);
        using var repeated = new StringContent(Batch);
        repeated.Headers.Add(header, new[] { signature, signature });
        (await client.PostAsync(Path, repeated)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var request = new HttpRequestMessage(HttpMethod.Post, Path);
        request.Headers.TransferEncodingChunked = true;
        request.Content = new StreamContent(new MemoryStream(new byte[1048577]));
        request.Headers.Add(header, signature);
        (await client.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
    }

    private static async Task<HttpStatusCode> PostAsync(HttpClient client, string body, bool tamper = false)
    {
        using var content = new StringContent(tamper ? body + " " : body);
        var signature = HMACSHA256.HashData("synthetic"u8, Encoding.UTF8.GetBytes(body));
        content.Headers.Add("X-Hub-Signature-256", "sha256=" + Convert.ToHexString(signature));
        using var result = await client.PostAsync(Path, content);
        return result.StatusCode;
    }
}
