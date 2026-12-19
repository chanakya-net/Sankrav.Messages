using System.Net.Http.Json;
using System.Text.Json;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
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
    internal TimeProvider? ReportClock { get; init; }
    private readonly string _name = Guid.NewGuid().ToString();
    internal const string Password = "synthetic local password";
    internal const string Token = "synthetic-application-secret-not-a-real-token";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("MessageBridge:WhatsApp:Mode", "Simulated");
        builder.UseSetting("Utility:Bindings:retail:ManifestKeyVariable", _name);
        builder.UseSetting("Utility:Bindings:retail:RegistrationKeyVariable", _name + "_files");
        builder.UseSetting("Admin:KeyDirectory", Path.Combine(Path.GetTempPath(), _name));
        builder.ConfigureServices(services =>
        {
            if (ReportClock != null)
            {
                services.AddSingleton(ReportClock);
            }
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
        });
    }

    internal HttpClient Browser() => CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"),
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
        foreach (var login in new[] { "alpha", "beta", "disabled" })
        {
            var account = new OperatorAccount { Scope = settings.Scope, Login = login, Enabled = login != "disabled", PasswordHash = "" };
            account.PasswordHash = new PasswordHasher<OperatorAccount>().HashPassword(account, Password);
            db.Add(account);
        }
        await db.SaveChangesAsync();
    }

    internal static async Task SignInAsync(HttpClient c, string name)
    {
        await TokenAsync(c, "/auth/start");
        using var result = await c.PostAsJsonAsync("/auth/sign-in", new Login(name, Password));
        result.EnsureSuccessStatusCode();
        await TokenAsync(c, "/v1/session");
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
