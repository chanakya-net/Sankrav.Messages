using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using MessageBridge.Admin;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.Infrastructure.Providers;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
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
        builder.Services.AddScoped<Infrastructure.Governance.ContactPolicy>();
        builder.Services.AddScoped<OperatorAccess>();
        builder.Services.AddScoped<DeliveryApi>();
        var reader = config.GetSection("Reporting:Reader").Get<DatabaseOptions>();
        if (reader != null)
        {
            reader.MaxPoolSize = 3;
            builder.Services.AddKeyedSingleton<NpgsqlDataSource>("reports", (_, _) => NpgsqlDataSourceFactory.Create(reader));
            builder.Services.AddKeyedScoped<MessageBridgeDbContext>("reports", (sp, _) =>
                new MessageBridgeDbContext(new DbContextOptionsBuilder<MessageBridgeDbContext>()
                    .UseNpgsql(sp.GetRequiredKeyedService<NpgsqlDataSource>("reports"), pg => pg.CommandTimeout(20)).Options));
        }
        else if (settings.Sender.Mode == WhatsAppMode.MetaLive)
        {
            throw new InvalidOperationException("Configure a dedicated report reader for production.");
        }
        builder.Services.AddScoped<ReportApi>();
        builder.Services.AddScoped<Infrastructure.Reporting.MonthlyClose>();
        builder.Services.AddSingleton<PasswordHasher<OperatorAccount>>();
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
        app.Use(async (context, next) =>
        {
            var response = context.Response;
            response.Headers.CacheControl = "no-cache, no-store";
            response.Headers.ContentSecurityPolicy = "default-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
            response.Headers["Referrer-Policy"] = "no-referrer";
            response.Headers.XContentTypeOptions = "nosniff";
            if (!context.Request.IsHttps)
            {
                response.StatusCode = 400;
                return;
            }
            await Failures.RunAsync(context, next);
        });
        app.UseStaticFiles();
        app.MapGet("/health/ready", async (MessageBridgeDbContext db) =>
            await db.Database.CanConnectAsync() && !(await db.Database.GetPendingMigrationsAsync()).Any()
                ? Results.Ok() : Results.StatusCode(503));
        foreach (var route in new[] { "/", "/templates", "/sign-in", "/overview", "/applications", "/usage", "/budgets", "/exceptions" })
        {
            app.MapGet(route, () => Results.File(Path.Combine(app.Environment.WebRootPath, "index.html"), "text/html"));
        }
        app.MapAccess();
        app.MapCatalog();
    }
}
