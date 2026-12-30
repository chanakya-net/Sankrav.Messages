using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Delivery;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.RateLimiting;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole();
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.None);
builder.Logging.AddFilter("Microsoft.EntityFrameworkCore", LogLevel.None);
builder.Logging.AddFilter("Npgsql", LogLevel.None);
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = Callbacks.Maximum);
Ingress.Configure(builder);
var callbacks = Callbacks.Register(builder);
var app = builder.Build();

Ingress.Protect(app);
app.UseRateLimiter();
app.MapGet("/webhooks/whatsapp", callbacks.Challenge).RequireRateLimiting("callbacks");
app.MapPost("/webhooks/whatsapp", callbacks.ReceiveAsync).RequireRateLimiting("callbacks");
app.MapGet("/health/live", () => Results.Ok()).RequireRateLimiting("health");
app.MapGet("/health/ready", Callbacks.ReadyAsync).RequireRateLimiting("health");
await app.RunAsync();

public sealed class WebhookHost;

internal sealed class Callbacks(CatalogSettings settings, string secret, string verify)
{
    internal const int Maximum = 1024 * 1024;

    internal static Callbacks Register(WebApplicationBuilder builder)
    {
        var config = builder.Configuration;
        var settings = CatalogSettings.Load(config);
        if (settings.Sender.Mode == MessageBridge.Infrastructure.Providers.WhatsAppMode.MetaDev &&
            (config.GetValue<bool>("Webhook:LocalHttp") || settings.Sender.GraphVersion != "v25.0"))
        {
            throw new InvalidOperationException("Dev Meta callbacks require the hosted TLS ingress.");
        }
        var secret = config["Webhook:Secret"];
        var verify = config["Webhook:Token"];
        if (string.IsNullOrWhiteSpace(secret) || string.IsNullOrWhiteSpace(verify) || secret == verify ||
            string.IsNullOrWhiteSpace(settings.Sender.PhoneNumberId) || string.IsNullOrWhiteSpace(settings.Sender.WabaId) ||
            settings.Sender.Mode is not (MessageBridge.Infrastructure.Providers.WhatsAppMode.MetaTest or
                MessageBridge.Infrastructure.Providers.WhatsAppMode.MetaLive or
                MessageBridge.Infrastructure.Providers.WhatsAppMode.MetaDev))
        {
            throw new InvalidOperationException("Configure separate webhook secrets and a dedicated account and sender.");
        }
        builder.Services.AddSingleton(_ => NpgsqlDataSourceFactory.Create(config.GetRequiredSection("Database").Get<DatabaseOptions>()!));
        builder.Services.AddDbContext<MessageBridgeDbContext>((sp, o) => o.UseNpgsql(sp.GetRequiredService<NpgsqlDataSource>()));
        return new Callbacks(settings, secret, verify);
    }

    internal IResult Challenge(HttpRequest request)
    {
        var query = request.Query;
        var challenge = query["hub.challenge"].ToString();
        return query["hub.mode"] == "subscribe" && query["hub.challenge"].Count == 1 && challenge.Length is > 0 and <= 256 &&
            query["hub.verify_token"].Count == 1 && CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(query["hub.verify_token"].ToString()), Encoding.UTF8.GetBytes(verify))
            ? Results.Text(challenge, "text/plain") : Results.StatusCode(403);
    }

    internal async Task<IResult> ReceiveAsync(HttpRequest request, MessageBridgeDbContext db, CancellationToken ct)
    {
        if (request.ContentLength > Maximum)
        {
            return Results.StatusCode(413);
        }
        var signature = request.Headers["X-Hub-Signature-256"];
        if (signature.Count != 1 || signature[0]?.Length != 71)
        {
            return Results.StatusCode(403);
        }
        var buffer = ArrayPool<byte>.Shared.Rent(Maximum + 1);
        try
        {
            var count = await request.Body.ReadAtLeastAsync(buffer.AsMemory(0, Maximum + 1), Maximum + 1, false, ct);
            if (count > Maximum)
            {
                return Results.StatusCode(413);
            }
            if (!CallbackBatch.Verify(buffer.AsSpan(0, count), signature[0]!, secret))
            {
                return Results.StatusCode(403);
            }
            using var json = JsonDocument.Parse(buffer.AsMemory(0, count));
            var items = CallbackBatch.Parse(json.RootElement, settings, DateTimeOffset.UtcNow);
            await CallbackBatch.StoreVerifiedAsync(db, settings, json.RootElement, items, ct);
            Ingress.Quarantined.Add(items.Count(i => i.Match == "Quarantined"));
            return Results.Ok();
        }
        catch (JsonException)
        {
            return Results.BadRequest();
        }
        catch (Exception e) when (e is NpgsqlException or TimeoutException or DbUpdateException)
        {
            Ingress.Report(request.HttpContext, e);
            return Results.StatusCode(503);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    internal static async Task<IResult> ReadyAsync(HttpContext context, MessageBridgeDbContext db, CancellationToken ct)
    {
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.Database.ExecuteSqlRawAsync("INSERT INTO delivery_inbox (\"Id\") SELECT NULL WHERE false", ct);
            return Results.Ok();
        }
        catch (NpgsqlException e)
        {
            Ingress.Report(context, e);
            return Results.StatusCode(503);
        }
    }
}
