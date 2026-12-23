using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing.Handlers;
using Microsoft.AspNetCore.WebUtilities;
using MessageBridge.Infrastructure.Identity;
using Sankrav.Identity.Client;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace MessageBridge.Admin.Tests;

internal sealed class AdminHost(MessageBridge.Publisher.IMessageBridgePublisher? publisher = null) : WebApplicationFactory<OperatorAccess>
{
    internal IApplicationProtector? Protector { get; init; }
    internal TimeProvider? ReportClock { get; init; }
    private readonly string _name = Guid.NewGuid().ToString();
    internal const string Token = "synthetic-application-secret-not-a-real-token";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("MessageBridge:WhatsApp:Mode", "Simulated");
        builder.UseSetting("Utility:Bindings:retail:ManifestKeyVariable", _name);
        builder.UseSetting("Utility:Bindings:retail:RegistrationKeyVariable", _name + "_files");
        builder.UseSetting("Admin:KeyDirectory", Path.Combine(Path.GetTempPath(), _name));
        builder.UseSetting("OperatorAccess:LocalInbox", "true");
        builder.UseSetting("OperatorAccess:IssuanceEnabled", "true");
        builder.UseSetting("OperatorAccess:RedemptionEnabled", "true");
        builder.UseSetting("OperatorIdentity:Issuer", FederatedTestProtocol.Issuer);
        builder.UseSetting("OperatorIdentity:Product", FederatedTestProtocol.Product);
        builder.UseSetting("OperatorIdentity:ClientId", FederatedTestProtocol.Client);
        builder.UseSetting("OperatorIdentity:PublicOrigin", FederatedTestProtocol.Origin);
        builder.UseSetting("OperatorIdentity:LogoutReturnPath", "/auth/logout-callback");
        builder.UseSetting("OperatorIdentity:CredentialReferences:Redemption", "identity--code-redemption--messages-sim-web-local");
        builder.UseSetting("OperatorIdentity:CredentialReferences:Invitations", "identity--product-invitation--messages-sim-web-local");
        builder.UseSetting("OperatorIdentity:CredentialReferences:Status", "identity--status-query--messages-sim");
        builder.UseSetting("OperatorIdentity:CredentialReferences:Signals", "identity--product-signal--messages-sim");
        builder.UseSetting("OperatorIdentity:CredentialReferences:Delivery", "identity--event-delivery--messages-sim");
        builder.ConfigureServices(services =>
        {
            if (Protector != null)
            {
                services.AddSingleton(Protector);
            }
            if (ReportClock != null)
            {
                services.AddSingleton(ReportClock);
            }
            services.Remove(services.Single(x => x.ServiceType == typeof(IHostedService)
                && x.ImplementationType == typeof(InvitationMailWorker)));
            services.RemoveAll<IInvitationClient>();
            services.AddSingleton<TestInvitationClient>();
            services.AddSingleton<IInvitationClient>(sp => sp.GetRequiredService<TestInvitationClient>());
            services.RemoveAll<IIdentityProtocolClient>();
            services.RemoveAll<IProductIdentityClient>();
            services.RemoveAll<IIdentityCredentialSource>();
            services.AddSingleton<FederatedTestProtocol>();
            services.AddSingleton<IIdentityProtocolClient>(sp => sp.GetRequiredService<FederatedTestProtocol>());
            services.AddSingleton<IProductIdentityClient>(sp => sp.GetRequiredService<FederatedTestProtocol>());
            services.AddSingleton<IIdentityCredentialSource, FederatedTestCredentials>();
            if (publisher != null)
            {
                services.AddSingleton(publisher);
            }
            services.RemoveAll<IDbContextOptionsConfiguration<MessageBridgeDbContext>>();
            services.RemoveAll<DbContextOptions<MessageBridgeDbContext>>();
            services.AddDbContext<MessageBridgeDbContext>(o => o.UseInMemoryDatabase(_name)
                .ReplaceService<IModelCustomizer, Model>()
                .ConfigureWarnings(x => x.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
            services.Remove(services.Single(x => x.ServiceType == typeof(IHostedService) && x.ImplementationType == typeof(CatalogWorker)));
            foreach (var reconciliation in services.Where(x => x.ServiceType == typeof(IHostedService)
                && x.ImplementationType == typeof(IdentityReconciliationWorker)).ToArray())
            {
                services.Remove(reconciliation);
            }
        });
    }

    internal HttpClient Browser(bool proofs = true) => proofs
        ? CreateDefaultClient(new Uri(FederatedTestProtocol.Origin), new ProofBrowserHandler(), new CookieContainerHandler())
        : CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri(FederatedTestProtocol.Origin),
            AllowAutoRedirect = false
        });

    internal void EnableContactTests()
    {
        var settings = Services.GetRequiredService<CatalogSettings>();
        settings.Rules.Enabled = true;
        settings.Rules.ConsentDays = 7;
        settings.Rules.Notice = "notice";
        settings.Sender.DigestKeyEnvironmentVariable = _name + "_test_digest";
        Environment.SetEnvironmentVariable(settings.Sender.DigestKeyEnvironmentVariable, Guid.NewGuid().ToString("N"));
    }

    internal async Task SeedAsync()
    {
        Environment.SetEnvironmentVariable(_name, Token);
        Environment.SetEnvironmentVariable(_name + "_files", Token + "-files");
        await using var scope = Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MessageBridgeDbContext>();
        var settings = scope.ServiceProvider.GetRequiredService<CatalogSettings>();
        await CatalogFixtures.SeedAsync(db, settings);
        await SeedOperatorsAsync();
    }

    internal async Task SeedOperatorsAsync()
    {
        await using var scope = Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MessageBridgeDbContext>();
        var settings = scope.ServiceProvider.GetRequiredService<CatalogSettings>();
        var now = scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow();
        db.Add(new IdentityStream
        {
            Scope = settings.Scope,
            Issuer = FederatedTestProtocol.Issuer,
            Product = FederatedTestProtocol.Product,
            Uncertain = false,
            LastReconciled = now
        });
        foreach (var login in new[] { "alpha", "beta", "disabled" })
        {
            var account = new OperatorAccount { Role = "Admin", Scope = settings.Scope, Login = login, Enabled = login != "disabled" };
            db.Add(account);
            var subject = FederatedTestProtocol.Subject(login);
            db.Add(new OperatorIdentityLink
            {
                Scope = settings.Scope,
                Issuer = FederatedTestProtocol.Issuer,
                Product = FederatedTestProtocol.Product,
                Subject = subject,
                AccountId = account.Id,
                State = "active",
                LinkedAt = now,
                ProtectedAt = now
            });
            db.Add(new IdentityProductSubject
            {
                Scope = settings.Scope,
                Issuer = FederatedTestProtocol.Issuer,
                Product = FederatedTestProtocol.Product,
                Subject = subject,
                RevisionFloor = 1,
                ContactVersion = 1
            });
        }
        await db.SaveChangesAsync();
    }

    internal static async Task SignInAsync(HttpClient c, string name)
    {
        var result = await AuthenticateAsync(c, name);
        if (result.GetProperty("outcome").GetString() != "authenticated")
        {
            throw new InvalidOperationException("Synthetic federated operator was not admitted.");
        }
        await TokenAsync(c, "/v1/session");
    }

    internal static async Task<JsonElement> AuthenticateAsync(HttpClient c, string name)
    {
        await TokenAsync(c, "/auth/start");
        var secret = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var digest = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));
        using var start = await ProofBrowserHandler.SendJsonAsync(c, "/auth/identity/start",
            new { tabDigest = digest, returnPage = "/templates", forceFresh = false });
        start.EnsureSuccessStatusCode();
        var result = await start.Content.ReadFromJsonAsync<JsonElement>();
        var authorization = new Uri(result.GetProperty("navigationUrl").GetString()!);
        var state = QueryHelpers.ParseQuery(authorization.Query)["state"].ToString();
        var callback = QueryHelpers.AddQueryString("/auth/identity/callback", new Dictionary<string, string?>
        {
            ["state"] = state,
            ["code"] = name,
            ["iss"] = FederatedTestProtocol.Issuer
        });
        using var redirected = await c.GetAsync(callback);
        if ((int)redirected.StatusCode != 303 || redirected.Headers.Location?.OriginalString != "/sign-in?complete=1")
        {
            throw new InvalidOperationException("Synthetic callback did not stage evidence.");
        }
        await TokenAsync(c, "/auth/start");
        using var completed = await ProofBrowserHandler.SendJsonAsync(c, "/auth/identity/complete", new { tabSecret = secret });
        completed.EnsureSuccessStatusCode();
        return await completed.Content.ReadFromJsonAsync<JsonElement>();
    }

    internal static async Task TokenAsync(HttpClient c, string url)
    {
        var data = await c.GetFromJsonAsync<JsonElement>(url);
        c.DefaultRequestHeaders.Remove("X-CSRF");
        c.DefaultRequestHeaders.Add("X-CSRF", data.GetProperty("csrf").GetString());
    }

    internal async Task UpdateAsync(Func<MessageBridgeDbContext, Task> action)
    {
        await using var scope = Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MessageBridgeDbContext>();
        await action(db);
        await db.SaveChangesAsync();
    }

    internal async Task ProcessAsync()
    {
        await using var scope = Services.CreateAsyncScope();
        var catalog = scope.ServiceProvider.GetRequiredService<TemplateCatalog>();
        await catalog.ProcessAsync(scope.ServiceProvider.GetRequiredService<CatalogClient>(), default);
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        Environment.SetEnvironmentVariable(_name + "_test_digest", null);
        Environment.SetEnvironmentVariable(_name, null);
        Environment.SetEnvironmentVariable(_name + "_files", null);
        var path = Path.Combine(Path.GetTempPath(), _name);
        if (Directory.Exists(path))
        {
            Directory.Delete(path, true);
        }
    }

    private sealed class Model(ModelCustomizerDependencies dependencies) : ModelCustomizer(dependencies)
    {
        public override void Customize(ModelBuilder modelBuilder, DbContext context)
        {
            base.Customize(modelBuilder, context);
            modelBuilder.Entity<MessageProcessingRecord>().Ignore(x => x.ProviderMetadata);
        }
    }
}
