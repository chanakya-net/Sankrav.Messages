using System.Security.Cryptography;
using MessageBridge.Application.Templates;
using MessageBridge.Contracts.V2;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Delivery;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace MessageBridge.Infrastructure.Tests.Utility;

public sealed class ApplicationKeyTests
{
    private sealed class CountingProtector(IApplicationProtector inner) : IApplicationProtector
    {
        public int Reads { get; private set; }
        public string Master => inner.Master;
        public Task<byte[]> WrapAsync(byte[] material, CancellationToken ct) => inner.WrapAsync(material, ct);
        public Task<byte[]> UnwrapAsync(string master, byte[] ciphertext, CancellationToken ct)
        {
            Reads++;
            return inner.UnwrapAsync(master, ciphertext, ct);
        }
    }

    private static ApplicationEdit Edit() => new("Order alerts", "", true, "Pilot")
    {
        Pricing = new(0.1357m, 0.1357m, 1.0185m, 100m)
    };

    [Fact]
    public async Task A_warm_cache_serves_messages_without_unwrap_calls_and_revocation_evicts_keys()
    {
        var file = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        try
        {
            using var s = new Scenario(simulate: true);
            var writer = new LocalProtector(file, true);
            writer.Initialize();
            var reader = new CountingProtector(new LocalProtector(file, false));
            await using var services = new ServiceCollection().AddSingleton(s.Db).BuildServiceProvider();
            using var worker = new ApplicationReconciler(services.GetRequiredService<IServiceScopeFactory>(),
                s.Settings, reader, new RouteCache(false, ""), NullLogger<ApplicationReconciler>.Instance);
            var edit = Edit();
            var h = (await s.Catalog.ManageAsync("alerts", edit, "create", "admin", writer, default)).ShouldNotBeNull();
            await worker.SynchronizeAsync(default);
            var key = await s.Catalog.Credentials.SingleAsync();
            key.Wrapped.Length.ShouldBe(92);
            Convert.ToBase64String(key.Wrapped).ShouldNotContain(h.EncryptionKey);
            key.Ready = DateTimeOffset.UtcNow;
            await s.Db.SaveChangesAsync();
            await VerifyCacheAsync(s, h);
            await worker.SynchronizeAsync(default);
            reader.Reads.ShouldBe(1);
            var rotated = (await s.Catalog.ManageAsync("alerts", edit with { Version = 1 }, "rotate", "admin",
                writer, default)).ShouldNotBeNull();
            // The second credential exists in PostgreSQL but has not been unwrapped here yet.
            await VerifyCacheAsync(s, h, true);
            await worker.SynchronizeAsync(default);
            reader.Reads.ShouldBe(2);
            s.Settings.ActiveSecret("alerts", 2).ShouldBe(rotated.EncryptionKey);
            s.Settings.ActiveSecret("alerts", 1).ShouldBe(h.EncryptionKey);
            key.Until = DateTimeOffset.UtcNow.AddSeconds(-1);
            await s.Db.SaveChangesAsync();
            await worker.SynchronizeAsync(default);
            s.Settings.ActiveSecret("alerts", 1).ShouldBeNull();
            await s.Catalog.ManageAsync("alerts", edit with { Version = 2 }, "revoke", "admin", writer, default);
            await worker.SynchronizeAsync(default);
            s.Settings.ActiveSecret("alerts", 2).ShouldBeNull();
            reader.Reads.ShouldBe(2);
            key.Wrapped[0] ^= 1;
            await Assert.ThrowsAnyAsync<CryptographicException>(() => RouteCache.LoadAsync(key, writer, default));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task A_cold_replica_keeps_the_overlap_key_available_when_the_new_version_cannot_load()
    {
        var file = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        try
        {
            using var s = new Scenario(simulate: true);
            var protector = new LocalProtector(file, true);
            var edit = Edit();
            var old = (await s.Catalog.ManageAsync("alerts", edit, "create", "admin", protector, default)).ShouldNotBeNull();
            var current = (await s.Catalog.ManageAsync("alerts", edit with { Version = 1 }, "rotate",
                "admin", protector, default)).ShouldNotBeNull();
            var key = await s.Catalog.Credentials.SingleAsync(k => k.Version == 2);
            var original = key.Wrapped;
            key.Wrapped = [];
            await s.Db.SaveChangesAsync();
            await using var services = new ServiceCollection().AddSingleton(s.Db).BuildServiceProvider();
            using var worker = new ApplicationReconciler(services.GetRequiredService<IServiceScopeFactory>(),
                s.Settings, protector, new RouteCache(false, ""), NullLogger<ApplicationReconciler>.Instance);
            await worker.SynchronizeAsync(default);
            s.Settings.ActiveSecret(old.App, old.Version).ShouldBe(old.EncryptionKey);
            s.Settings.ActiveSecret(current.App, current.Version).ShouldBeNull();
            await VerifyCacheAsync(s, old, true);
            await VerifyRecoveryAsync(s, worker, key, original, current);
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static async Task VerifyRecoveryAsync(Scenario s, ApplicationReconciler worker, ApplicationKey key,
        byte[] original, Handoff current)
    {
        var route = "local:" + UtilityWire.Route(current.App);
        var envelope = UtilityWire.Protect([1, 2], route, current.EncryptionKey);
        using var cancel = new CancellationTokenSource();
        var pending = ApplicationAccess.OpenEnvelopeAsync(s.Db, s.Settings, current.App, envelope, route, cancel.Token);
        pending.IsCompleted.ShouldBeFalse();
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        key.Wrapped = original;
        await s.Db.SaveChangesAsync();
        await worker.SynchronizeAsync(default);
        (await ApplicationAccess.OpenEnvelopeAsync(s.Db, s.Settings, current.App, envelope, route, default)).Version.ShouldBe(2);
    }

    private static async Task VerifyCacheAsync(Scenario s, Handoff h, bool lagging = false)
    {
        var route = "local:" + UtilityWire.Route(h.App);
        var draft = CatalogFixtures.Examples().First(d => d.Variant == "Text");
        var c = Scenario.Request(draft);
        c.ApplicationOnly = true;
        c.ClearTenantId();
        c.ApplicationId = h.App;
        s.Settings.Route(h.App).ShouldNotBeNull();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        for (var n = 0; n < 100; n++)
        {
            c.MessageId = Guid.NewGuid().ToString("N");
            var request = new UtilityJob(h.App, route, UtilityWire.Seal(c, route, h.EncryptionKey).Payload);
            var verified = await ApplicationAccess.OpenAsync(s.Db, s.Settings, request, timeout.Token);
            verified!.Value.Item1.MessageId.ShouldBe(c.MessageId);
        }
        if (lagging)
        {
            return;
        }
        foreach (var secret in new[] { h.EncryptionKey, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) })
        {
            c.ApplicationId = "other";
            var request = new UtilityJob(h.App, route, UtilityWire.Seal(c, route, secret).Payload);
            (await ApplicationAccess.OpenAsync(s.Db, s.Settings, request, default)).ShouldBeNull();
        }
        (await s.Catalog.History.CountAsync(a => a.Action == "Authentication failed")).ShouldBe(2);
        (await s.Db.Set<WhatsAppAttempt>().AnyAsync()).ShouldBeFalse();
    }
}
