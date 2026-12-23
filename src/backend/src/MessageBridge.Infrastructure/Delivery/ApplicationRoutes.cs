using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using MassTransit;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.Infrastructure.Providers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MessageBridge.Infrastructure.Delivery;

public static class ApplicationRoutes
{
    public static void Register(IServiceCollection services, IConfiguration config, CatalogSettings settings,
        bool worker, bool testSends = false)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(services);
        if (config["Applications:VaultKey"] is { Length: > 0 })
        {
            services.AddSingleton<IApplicationProtector>(new VaultProtector(config));
        }
        else if (config["Applications:LocalKeyFile"] is { Length: > 0 } file &&
            (settings.Simulation || settings.Sender.Mode == WhatsAppMode.MetaTest) &&
            settings.Environment is "local" or "metatest")
        {
            var local = new LocalProtector(file, worker);
            local.Initialize();
            services.AddSingleton<IApplicationProtector>(local);
        }
        else
        {
            return;
        }
        if (worker)
        {
            if (config["MessageBridge:Topology:EnvironmentPrefix"] != settings.Environment ||
                settings.Sender.DigestKey is not { Length: >= 32 })
            {
                throw new InvalidOperationException("Check the application environment and sender digest.");
            }
            RegisterBroker(services, config, settings);
        }
        if (!worker && !testSends)
        {
            return;
        }
        if (worker)
        {
            services.AddHostedService<DeliveryWorker>();
        }
        services.AddSingleton(new RouteCache(worker, config["Applications:FileContainer"] ?? ""));
        services.AddHostedService<ApplicationReconciler>();
    }

    private static void RegisterBroker(IServiceCollection services, IConfiguration config, CatalogSettings settings)
    {
        if (settings.Environment == "dev" || !string.IsNullOrWhiteSpace(config["Applications:AgentUri"]) ||
            !string.IsNullOrWhiteSpace(config["Applications:AgentKey"]))
        {
            services.AddSingleton<IBrokerAccess>(new AgentBrokerAccess(config, settings.Environment));
            return;
        }

        services.AddHttpClient<IBrokerAccess, BrokerAccess>(c =>
        {
            var url = new Uri(config["Applications:ManagementUri"]!);
            if (url.Scheme != "https" && !(url.Scheme == "http" && settings.Environment is "metatest" or "local" &&
                settings.Sender.Mode is WhatsAppMode.MetaTest or WhatsAppMode.Simulated))
            {
                throw new InvalidOperationException("Use HTTPS for broker management.");
            }
            c.BaseAddress = url;
            c.Timeout = TimeSpan.FromSeconds(8);
            var user = config["Applications:ManagementUser"] ?? config["RabbitMq:Username"];
            var password = config["Applications:ManagementPassword"] ?? config["RabbitMq:Password"];
            var credentials = $"{user}:{password}";
            c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials)));
        }).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
    }
}

internal interface IBrokerAccess
{
    Task SetAsync(ApplicationKey key, string exchange, bool remove, CancellationToken ct);
}

internal sealed class BrokerAccess(HttpClient http, IConfiguration config) : IBrokerAccess
{
    public async Task SetAsync(ApplicationKey key, string exchange, bool remove, CancellationToken ct)
    {
        var user = "users/" + Uri.EscapeDataString(key.BrokerUser);
        if (remove)
        {
            using var deleted = await http.DeleteAsync(user, ct);
            if (deleted.StatusCode != HttpStatusCode.NotFound)
            {
                deleted.EnsureSuccessStatusCode();
            }
            return;
        }
        var vhost = Uri.EscapeDataString(config["RabbitMq:VirtualHost"] ?? "/");
        using var created = await http.PutAsJsonAsync(user, new
        {
            password_hash = key.BrokerHash,
            hashing_algorithm = "rabbit_password_hashing_sha256",
            tags = Array.Empty<string>()
        }, ct);
        created.EnsureSuccessStatusCode();
        using var granted = await http.PutAsJsonAsync($"permissions/{vhost}/{Uri.EscapeDataString(key.BrokerUser)}", new
        {
            configure = "^$",
            write = "^" + System.Text.RegularExpressions.Regex.Escape(exchange) + "$",
            read = "^$"
        }, ct);
        granted.EnsureSuccessStatusCode();
    }
}

internal sealed class RouteCache(bool worker, string container)
{
    public bool IsWorker => worker;
    public string Container => container;
    public static async Task<string> LoadAsync(ApplicationKey key, IApplicationProtector protector, CancellationToken ct)
    {
        var raw = await protector.UnwrapAsync(key.Master, key.Wrapped, ct);
        try
        {
            if (raw.Length != 64 || !CryptographicOperations.FixedTimeEquals(key.Context(), raw.AsSpan(0, 32)))
            {
                throw new CryptographicException();
            }
            return Convert.ToBase64String(raw, 32, 32);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
        }
    }
}

internal sealed class ApplicationReconciler(IServiceScopeFactory scopes, CatalogSettings settings,
    IApplicationProtector protector, RouteCache cache, ILogger<ApplicationReconciler> log) : BackgroundService
{
    private readonly Dictionary<string, HostReceiveEndpointHandle> _handles = [];
    private readonly HashSet<string> _provisioned = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SynchronizeAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested && Recoverable(ex))
            {
                log.LogWarning("Application registry refresh failed. Retrying.");
            }
            await Task.Delay(TimeSpan.FromSeconds(4), stoppingToken);
        }
    }

    private static bool Recoverable(Exception ex) => ex is InvalidOperationException or HttpRequestException or
        IOException or CryptographicException or Azure.RequestFailedException or Azure.Identity.AuthenticationFailedException or
        Npgsql.NpgsqlException or DbUpdateException or TimeoutException or OperationCanceledException or
        MassTransitException or ArgumentException or FormatException;

    internal async Task SynchronizeAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<MessageBridgeDbContext>();
        if (cache.IsWorker)
        {
            await KeepStoredKeysAsync(db, ct);
        }
        var rows = await db.Set<ApplicationKey>().Where(k => k.Scope == settings.Scope && !k.Removed)
            .OrderByDescending(k => k.Version).ToListAsync(ct);
        var now = DateTimeOffset.UtcNow;
        foreach (var group in rows.GroupBy(k => k.ApplicationId))
        {
            var app = group.Key;
            if (!Contracts.V2.UtilityWire.ValidApp(app) || settings.Bindings.ContainsKey(app))
            {
                continue;
            }
            var active = group.Where(k => k.Active(now)).ToArray();
            try
            {
                if (cache.IsWorker)
                {
                    foreach (var retired in group.Where(k => !k.Active(now)))
                    {
                        await RemoveRetiredAsync(sp, retired, ct);
                    }
                }
                if (active.Length == 0)
                {
                    settings.Runtime.TryRemove(app, out _);
                    continue;
                }
                await RefreshAsync(sp, app, active, ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested && Recoverable(e))
            {
                log.LogWarning("Application {Application} provisioning failed ({Failure}). Retrying.", app, e.GetType().Name);
                if (cache.IsWorker && active.Length != 0)
                {
                    active[0].Issue = "Connection unavailable. Retrying automatically.";
                }
            }
        }
        foreach (var app in settings.Runtime.Keys.Where(id => !rows.Any(k => k.ApplicationId == id && k.Active(now))))
        {
            settings.Runtime.TryRemove(app, out _);
        }
        if (cache.IsWorker)
        {
            await db.SaveChangesAsync(ct);
        }
    }

    private async Task RemoveRetiredAsync(IServiceProvider sp, ApplicationKey retired, CancellationToken ct)
    {
        try
        {
            await SetBrokerAsync(sp, retired, "", true, ct);
            _provisioned.Remove(retired.BrokerUser);
        }
        catch (Exception e) when (!ct.IsCancellationRequested && Recoverable(e))
        {
            log.LogWarning("Could not retire broker access for {Application}. Retrying.", retired.ApplicationId);
        }
    }

    // Serialize changes to one RabbitMQ principal across replicas without locking the dispatch catalog.
    private static async Task<bool> SetBrokerAsync(IServiceProvider sp, ApplicationKey key, string exchange,
        bool remove, CancellationToken ct)
    {
        var db = sp.GetRequiredService<MessageBridgeDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (db.Database.IsRelational())
        {
            await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key.BrokerUser}, 42))", ct);
        }
        await db.Entry(key).ReloadAsync(ct);
        if (key.Removed || remove == key.Active(DateTimeOffset.UtcNow))
        {
            return false;
        }
        await sp.GetRequiredService<IBrokerAccess>().SetAsync(key, exchange, remove, ct);
        key.Removed = remove;
        if (!remove)
        {
            key.Ready ??= DateTimeOffset.UtcNow;
            key.Issue = null;
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    // Expired keys can only decrypt work that was already admitted. Never expose them to broker intake.
    private async Task KeepStoredKeysAsync(MessageBridgeDbContext db, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var retained = await db.Set<ApplicationKey>().AsNoTracking()
            .Where(k => k.Scope == settings.Scope && !k.Revoked && k.Until <= now &&
                (db.Set<Governance.ReadyWork>().Any(w => w.Scope == k.Scope && w.App == k.ApplicationId &&
                    w.KeyVersion == k.Version) ||
                 db.Set<ProtectedWhatsAppPayload>().Any(p => p.KeyVersion == k.Version && p.ExpiresAt > now &&
                    db.Set<WhatsAppDispatch>().Any(d => d.Id == p.DispatchId && d.Scope == k.Scope &&
                        d.ApplicationId == k.ApplicationId)))).ToListAsync(ct);
        var needed = retained.Select(k => (k.ApplicationId, k.Version)).ToHashSet();
        foreach (var id in settings.Archived.Keys.Where(id => !needed.Contains(id)))
        {
            settings.Archived.TryRemove(id, out _);
        }
        foreach (var k in retained)
        {
            try
            {
                settings.Archived[(k.ApplicationId, k.Version)] = settings.StoredSecret(k.ApplicationId, k.Version)
                    ?? await RouteCache.LoadAsync(k, protector, ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested && Recoverable(e))
            {
                log.LogWarning("Stored key unavailable for {Application}. Retrying.", k.ApplicationId);
            }
        }
    }

    private async Task<ApplicationKey[]> LoadAvailableAsync(string app, ApplicationKey[] active, CancellationToken ct)
    {
        var old = settings.Runtime.GetValueOrDefault(app);
        var binding = new Binding { Policy = "Allow", Container = cache.Container, Prefix = app };
        foreach (var key in active)
        {
            try
            {
                binding.Secrets[key.Version] = old?.Secret(key.Version) ?? await RouteCache.LoadAsync(key, protector, ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested && Recoverable(e))
            {
                key.Issue = "Key unavailable. Retrying automatically.";
                log.LogWarning("Could not load credential {Version} for {Application}. Retrying.", key.Version, app);
            }
        }
        if (binding.Secrets.Count != 0)
        {
            binding.KeyVersion = binding.Secrets.Keys.Max();
            settings.Runtime[app] = binding;
        }
        return active.Where(k => binding.Secrets.ContainsKey(k.Version)).ToArray();
    }

    private async Task RefreshAsync(IServiceProvider sp, string app, ApplicationKey[] active, CancellationToken ct)
    {
        active = await LoadAvailableAsync(app, active, ct);
        if (active.Length == 0)
        {
            settings.Runtime.TryRemove(app, out _);
            return;
        }
        if (!cache.IsWorker)
        {
            return;
        }
        var exchange = settings.Environment + "-" + Contracts.V2.UtilityWire.Route(app);
        if (!_handles.TryGetValue(app, out var handle))
        {
            var connector = sp.GetRequiredService<IReceiveEndpointConnector>();
            handle = connector.ConnectReceiveEndpoint(exchange, (context, endpoint) =>
            {
                endpoint.ConfigureConsumeTopology = false;
                endpoint.PublishFaults = false;
                endpoint.UseMessageRetry(r => r.Immediate(2));
                if (settings.Rules.Enabled)
                {
                    endpoint.Handler<Contracts.V2.ContactEnvelope>(c =>
                        UtilityRoutes.ControlAsync(c, context, settings, app, settings.Environment));
                }
                endpoint.Handler<Contracts.V2.UtilityEnvelope>(c =>
                    UtilityRoutes.ConsumeAsync(c, context, settings, app, settings.Environment));
            });
            _handles.Add(app, handle);
        }
        try
        {
            await handle.Ready.WaitAsync(TimeSpan.FromSeconds(15), ct);
        }
        catch when (handle.Ready.IsFaulted || handle.Ready.IsCanceled)
        {
            _handles.Remove(app);
            await handle.StopAsync(ct);
            throw;
        }
        foreach (var key in active)
        {
            if (!_provisioned.Contains(key.BrokerUser))
            {
                if (!await SetBrokerAsync(sp, key, exchange, false, ct))
                {
                    continue;
                }
                _provisioned.Add(key.BrokerUser);
            }
            key.Ready ??= DateTimeOffset.UtcNow;
            key.Issue = null;
        }
    }
}
