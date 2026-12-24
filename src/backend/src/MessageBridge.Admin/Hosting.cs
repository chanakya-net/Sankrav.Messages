using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using MessageBridge.Admin;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.Infrastructure.Providers;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MessageBridge.Admin;

internal static class Hosting
{
    internal static void Register(WebApplicationBuilder builder)
    {
        var config = builder.Configuration;
        var settings = CatalogSettings.Load(config);
        if (settings.Sender.Mode == WhatsAppMode.MetaLive ? !CatalogClient.CatalogAccess(settings.Sender) :
            new WhatsAppOptionsValidator().Validate(null, settings.Sender).Failed)
        {
            throw new InvalidOperationException("Check account and catalog credentials.");
        }
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.EntityFrameworkCore", LogLevel.Warning);
        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton(_ => NpgsqlDataSourceFactory.Create(config.GetSection("Database").Get<DatabaseOptions>()!));
        builder.Services.AddDbContext<MessageBridgeDbContext>((sp, o) => o.UseNpgsql(sp.GetRequiredService<NpgsqlDataSource>()));
        builder.Services.AddScoped<TemplateCatalog>();
        builder.Services.AddScoped<Infrastructure.Governance.Accounts>();
        builder.Services.AddScoped<Infrastructure.Governance.MetaRates>();
        builder.Services.AddScoped<Infrastructure.Governance.ContactPolicy>();
        builder.Services.AddScoped<OperatorAccess>();
        builder.Services.AddScoped<Infrastructure.Identity.InvitationService>();
        builder.Services.AddHostedService<InvitationMailWorker>();
        builder.Services.AddScoped<ProductBootstrap>();
        builder.Services.AddScoped<DeliveryApi>();
        ReportServices.Register(builder, settings);
        OperatorFederation.Register(builder, settings);
        Infrastructure.Delivery.ApplicationRoutes.Register(builder.Services, config, settings, false,
            TestMessages.Enabled(settings, config));
        TestMessages.Register(builder, settings);
        if (TestMessages.Enabled(settings, config) && config.GetValue<bool>("Delivery:Resend"))
        {
            builder.Services.AddHostedService<LinkedPublisher>();
        }
        Security(builder, config, settings);
        Services(builder);
    }

    internal static void Security(WebApplicationBuilder builder, IConfiguration config, CatalogSettings settings)
    {
        var ring = builder.Services.AddDataProtection().SetApplicationName("MessageBridge.Admin." + settings.Scope);
        if (config["Admin:KeyDirectory"] is { Length: > 0 } directory)
        {
            ring.PersistKeysToFileSystem(new DirectoryInfo(directory));
        }
        builder.Services.AddAntiforgery(o =>
        {
            o.Cookie.Name = settings.Sender.Mode == WhatsAppMode.MetaTest ? "__Host-mb-meta-xsrf" : "__Host-mb-xsrf";
            o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            o.Cookie.SameSite = SameSiteMode.Strict;
            o.HeaderName = "X-CSRF";
        });
    }

    internal static void Services(WebApplicationBuilder builder)
    {
        builder.Services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.RespectNullableAnnotations = true;
            o.SerializerOptions.RespectRequiredConstructorParameters = true;
            o.SerializerOptions.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
        });
        builder.Services.AddHttpClient<CatalogClient>(c =>
        {
            c.Timeout = TimeSpan.FromSeconds(30);
            c.MaxResponseContentBufferSize = 2 * 1024 * 1024;
        }).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() =>
            new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
        builder.Services.AddHostedService<CatalogWorker>();
    }

    internal static void Pipeline(WebApplication app)
    {
        BrowserSecurity.Install(app);
        app.UseStaticFiles(new StaticFileOptions
        {
            OnPrepareResponse = context =>
            {
                context.Context.Response.Headers.CacheControl =
                    BrowserSecurity.StaticCacheControl(context.Context.Request.Path);
            },
        });
        PublisherIdentity.Map(app);
        app.MapGet("/auth/logout-callback", () => Results.LocalRedirect("/sign-in"));
        app.MapGet("/health/ready", async (MessageBridgeDbContext db) =>
            await db.Database.CanConnectAsync() && !(await db.Database.GetPendingMigrationsAsync()).Any()
                ? Results.Ok() : Results.StatusCode(503));
        foreach (var route in new[] { "/", "/templates", "/sign-in", "/overview", "/applications", "/test-send", "/usage", "/budgets",
            "/meta-rates", "/exceptions", "/join", "/people" })
        {
            app.MapGet(route, () => Results.File(Path.Combine(app.Environment.WebRootPath, "index.html"), "text/html"));
        }
        app.MapAccess();
        app.MapCatalog();
    }
}
