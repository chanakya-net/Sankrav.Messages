using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Delivery;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace MessageBridge.Infrastructure.Tests.Utility;

public sealed class ApplicationPolicyTests
{
    [Fact]
    public async Task Only_the_configured_key_and_vault_can_be_used_for_unwrapping()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        const string root = "https://example.vault.azure.net/keys/messages/";
        const string version = "0123456789abcdef0123456789abcdef";
        config["Applications:VaultKey"] = root + version;
        var services = new ServiceCollection();
        ApplicationRoutes.Register(services, config, new CatalogSettings(), false);
        await using var provider = services.BuildServiceProvider();
        var protector = provider.GetRequiredService<IApplicationProtector>();
        protector.Master.ShouldBe(root + version);
        foreach (var bad in new[] { root, root + "bad", root + version + "?query", root + version + "#fragment",
            "https://other.vault.azure.net/keys/messages/" + version, "https://example.vault.azure.net/keys/other/" + version,
            "https://example.invalid/keys/messages/" + version, "http://example.vault.azure.net/keys/messages/" + version })
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => protector.UnwrapAsync(bad, [], default));
        }
    }

    [Theory]
    [InlineData("production", "http://broker/api/", false)]
    [InlineData("production", "https://broker/api/", true)]
    [InlineData("local", "http://broker/api/", true)]
    [InlineData("metatest", "http://broker/api/", true)]
    [InlineData("local", "ftp://broker/api/", false)]
    public async Task Worker_requires_matching_scope_digest_and_secure_broker_management(
        string environment, string url, bool allowed)
    {
        using var s = new Scenario();
        s.Settings.Environment = environment;
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config["Applications:VaultKey"] = "https://example.vault.azure.net/keys/main/0123456789abcdef0123456789abcdef";
        config["Applications:ManagementUri"] = url;
        config["Applications:ManagementUser"] = "example";
        config["Applications:ManagementPassword"] = "example";
        Should.Throw<InvalidOperationException>(() => ApplicationRoutes.Register(new ServiceCollection(), config, s.Settings, true));
        config["MessageBridge:Topology:EnvironmentPrefix"] = environment;
        var empty = new CatalogSettings { Environment = environment };
        Should.Throw<InvalidOperationException>(() => ApplicationRoutes.Register(new ServiceCollection(), config, empty, true));
        var services = new ServiceCollection().AddSingleton<IConfiguration>(config);
        ApplicationRoutes.Register(services, config, s.Settings, true);
        await using var provider = services.BuildServiceProvider();
        if (allowed)
        {
            provider.GetRequiredService<IBrokerAccess>().ShouldNotBeNull();
        }
        else
        {
            Should.Throw<InvalidOperationException>(() => provider.GetRequiredService<IBrokerAccess>());
        }
    }

    [Fact]
    public async Task A_missing_or_invalid_local_key_fails_closed()
    {
        var file = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        try
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
            config["Applications:LocalKeyFile"] = file;
            var services = new ServiceCollection();
            var settings = new CatalogSettings { Environment = "production" };
            ApplicationRoutes.Register(services, config, settings, true);
            services.ShouldBeEmpty();
            using var s = new Scenario(simulate: true);
            Should.Throw<FileNotFoundException>(() => ApplicationRoutes.Register(services, config, s.Settings, false));
            await File.WriteAllBytesAsync(file, [1, 2]);
            Should.Throw<InvalidDataException>(() => ApplicationRoutes.Register(services, config, s.Settings, true));
            File.Delete(file);
            config["MessageBridge:Topology:EnvironmentPrefix"] = "local";
            ApplicationRoutes.Register(services, config, s.Settings, true);
            await using var provider = services.BuildServiceProvider();
            var protector = provider.GetRequiredService<IApplicationProtector>();
            await Assert.ThrowsAsync<CryptographicException>(() => protector.UnwrapAsync("other", new byte[92], default));
            await Assert.ThrowsAsync<CryptographicException>(() => protector.UnwrapAsync(protector.Master, [], default));
            var k = Key();
            k.Wrapped = await protector.WrapAsync(new byte[64], default);
            await Assert.ThrowsAsync<CryptographicException>(() => RouteCache.LoadAsync(k, protector, default));
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static ApplicationKey Key() => new()
    {
        Scope = "test",
        ApplicationId = "alerts",
        Version = 1,
        BrokerUser = "mb-test",
        BrokerHash = "hashed",
        Master = "local-v1",
        Wrapped = [],
        ControlHash = "control",
        ReadHash = "read"
    };

    [Fact]
    public async Task Provisioning_limits_the_broker_user_to_one_exchange_and_retries_deletion_safely()
    {
        using var handler = new Recorder();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://broker.example.com/api/") };
        var broker = new BrokerAccess(http, new ConfigurationBuilder().AddInMemoryCollection().Build());
        var key = Key();
        await broker.SetAsync(key, "local-alerts.send", false, default);
        handler.Paths.ShouldBe(["/api/users/mb-test", "/api/permissions/%2F/mb-test"]);
        using var user = JsonDocument.Parse(handler.Bodies[0]);
        user.RootElement.GetProperty("password_hash").GetString().ShouldBe(key.BrokerHash);
        using var policy = JsonDocument.Parse(handler.Bodies[1]);
        policy.RootElement.GetProperty("configure").GetString().ShouldBe("^$");
        policy.RootElement.GetProperty("read").GetString().ShouldBe("^$");
        policy.RootElement.GetProperty("write").GetString().ShouldBe(@"^local-alerts\.send$");
        handler.Status = HttpStatusCode.NotFound;
        await broker.SetAsync(key, "", true, default);
        handler.Status = HttpStatusCode.ServiceUnavailable;
        await Assert.ThrowsAsync<HttpRequestException>(() => broker.SetAsync(key, "", true, default));
        await Assert.ThrowsAsync<HttpRequestException>(() => broker.SetAsync(key, "alerts", false, default));
    }

    [Fact]
    public async Task Worker_retries_failed_broker_cleanup_and_reloads_only_keys_needed_for_queued_work()
    {
        using var s = new Scenario(simulate: true);
        using var handler = new Recorder { Status = HttpStatusCode.ServiceUnavailable };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://broker.example.com/api/") };
        await using var services = BrokerServices(s, http);
        var file = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        try
        {
            var protector = new LocalProtector(file, true);
            using var worker = new ApplicationReconciler(services.GetRequiredService<IServiceScopeFactory>(),
                s.Settings, protector, new RouteCache(true, ""), NullLogger<ApplicationReconciler>.Instance);
            var (h, key, work) = await PrepareQueuedKeyAsync(s, protector);
            var next = await s.Catalog.ManageAsync(h.App, new ApplicationEdit("Alerts", "", true, "Rotate", Version: 1),
                "rotate", "operator", protector, default);
            await worker.SynchronizeAsync(default);
            s.Settings.ActiveSecret(h.App, 2).ShouldBe(next!.EncryptionKey);
            key.Removed.ShouldBeFalse();
            s.Settings.StoredSecret(h.App, 1).ShouldBe(h.EncryptionKey);
            s.Settings.ActiveSecret(h.App, 1).ShouldBeNull();
            handler.Status = HttpStatusCode.NotFound;
            await worker.SynchronizeAsync(default);
            key.Removed.ShouldBeTrue();
            handler.Paths.Count.ShouldBe(2);
            s.Db.Remove(work);
            await s.Db.SaveChangesAsync();
            await worker.SynchronizeAsync(default);
            s.Settings.StoredSecret(h.App, 1).ShouldBeNull();
            handler.Paths.Count.ShouldBe(2);
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static ServiceProvider BrokerServices(Scenario s, HttpClient http)
    {
        var broker = new BrokerAccess(http, new ConfigurationBuilder().Build());
        return new ServiceCollection().AddSingleton(s.Db).AddSingleton<IBrokerAccess>(broker).BuildServiceProvider();
    }

    private static async Task<(Handoff, ApplicationKey, Governance.ReadyWork)> PrepareQueuedKeyAsync(
        Scenario s, LocalProtector protector)
    {
        var edit = new ApplicationEdit("Alerts", "", true, "Pilot") { Pricing = new(0.1357m, 0.1357m, 1.0185m, 100m) };
        var h = (await s.Catalog.ManageAsync("alerts", edit, "create", "operator", protector, default)).ShouldNotBeNull();
        var key = await s.Catalog.Credentials.SingleAsync();
        key.Until = DateTimeOffset.UtcNow.AddSeconds(-1);
        var work = new Governance.ReadyWork
        {
            App = h.App,
            Merchant = "",
            Scope = s.Settings.Scope,
            DispatchId = Guid.NewGuid(),
            KeyVersion = 1,
            Envelope = [1]
        };
        s.Db.Add(work);
        await s.Db.SaveChangesAsync();
        return (h, key, work);
    }

    private sealed class Recorder : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        public List<string> Bodies { get; } = [];
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Paths.Add(request.RequestUri!.AbsolutePath);
            Bodies.Add(request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(Status);
        }
    }

    [Fact]
    public async Task Disabled_stale_expired_and_over_limit_requests_are_rejected()
    {
        using var s = new Scenario(simulate: true);
        var c = Scenario.Request(CatalogFixtures.Examples().First(d => d.Variant == "Text"));
        c.ApplicationOnly = true;
        c.ApplicationId = "alerts";
        c.ClearTenantId();
        var rule = new ApplicationAccess(s.Db, s.Catalog, s.Settings);
        var p = new Product { ApplicationId = c.ApplicationId, Scope = s.Settings.Scope, CredentialVersion = 1, Enabled = false };
        var d = new WhatsAppDispatch
        {
            ApplicationId = p.ApplicationId,
            Scope = p.Scope,
            CredentialVersion = 1,
            TenantId = "",
            TransactionReference = "test",
            DestinationDigest = "digest",
            TemplateRevision = "v1",
            Locale = "en-US",
            Policy = "Allow"
        };
        (await rule.CheckAsync(p, c, d)).ShouldBe("ApplicationDisabled");
        p.Enabled = true;
        (await rule.CheckAsync(p, c, d)).ShouldBe("CredentialInactive");
        var key = new ApplicationKey
        {
            Scope = p.Scope,
            ApplicationId = p.ApplicationId,
            Version = 1,
            Master = "test",
            BrokerHash = "hashed",
            BrokerUser = "mb-test",
            Wrapped = [],
            ControlHash = "control",
            ReadHash = "read"
        };
        s.Db.Add(key);
        s.Db.Add(d);
        await s.Db.SaveChangesAsync();
        (await rule.CheckAsync(p, c, d)).ShouldBeNull();
        d.GrantId = Guid.NewGuid();
        key.Ready = DateTimeOffset.UtcNow;
        await s.Db.SaveChangesAsync();
        (await rule.CheckAsync(p, c, d)).ShouldBeNull();
        p.AcceptAfter = DateTimeOffset.UtcNow;
        (await rule.CheckAsync(p, c, d)).ShouldBe("CredentialInactive");
        p.AcceptAfter = default;
        p.PerSecond = 2;
        p.PerDay = 2;
        p.PerMonth = 2;
        s.Db.Add(new WhatsAppAttempt { DispatchId = d.Id, SenderId = "test", StartedAt = DateTimeOffset.UtcNow });
        await s.Db.SaveChangesAsync();
        (await rule.CheckAsync(p, c, d)).ShouldBeNull();
        p.PerSecond = 1;
        (await rule.CheckAsync(p, c, d)).ShouldBe("ApplicationRateLimited");
        p.PerSecond = null;
        p.PerDay = 1;
        (await rule.CheckAsync(p, c, d)).ShouldBe("ApplicationLimitReached");
        p.PerDay = null;
        p.PerMonth = 1;
        (await rule.CheckAsync(p, c, d)).ShouldBe("ApplicationLimitReached");
        p.PerMonth = null;
        key.Until = DateTimeOffset.UtcNow.AddSeconds(-1);
        await s.Db.SaveChangesAsync();
        (await rule.CheckAsync(p, c, d)).ShouldBeNull();
        d.GrantId = null;
        (await rule.CheckAsync(p, c, d)).ShouldBe("CredentialInactive");
    }
}
