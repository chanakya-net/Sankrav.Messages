using System.Diagnostics.Metrics;
using System.Net;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;

internal static class Ingress
{
    private static readonly Meter Meter = new("MessageBridge.Webhooks");
    private static readonly Counter<long> Responses = Meter.CreateCounter<long>("webhook.responses");
    internal static readonly Counter<long> Quarantined = Meter.CreateCounter<long>("webhook.quarantined");

    internal static void Configure(WebApplicationBuilder builder)
    {
        var windowSeconds = builder.Configuration.GetValue("Webhook:RateWindowSeconds", 1);
        if (windowSeconds is < 1 or > 60)
        {
            throw new InvalidOperationException("Use a webhook rate window between 1 and 60 seconds.");
        }
        var callbackWindow = TimeSpan.FromSeconds(windowSeconds);
        builder.Services.AddOpenTelemetry().ConfigureResource(r => r.AddService("MessageBridge.Webhooks"))
            .WithMetrics(metrics =>
            {
                metrics.AddMeter(Meter.Name);
                if (builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"] is { Length: > 0 })
                {
                    metrics.AddOtlpExporter();
                }
            });
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = 429;
            // Bound aggregate work before a request rents its body buffer or verifies its signature.
            options.GlobalLimiter = PartitionedRateLimiter.CreateChained(
                PartitionedRateLimiter.Create<HttpContext, string>(context =>
                    context.Request.Path.StartsWithSegments("/webhooks")
                        ? RateLimitPartition.GetFixedWindowLimiter("webhook-host",
                            _ => new FixedWindowRateLimiterOptions
                            {
                                PermitLimit = 40,
                                Window = callbackWindow,
                                QueueLimit = 0
                            })
                        : RateLimitPartition.GetNoLimiter("other")),
                PartitionedRateLimiter.Create<HttpContext, string>(context =>
                    context.Request.Path.StartsWithSegments("/webhooks")
                        ? RateLimitPartition.GetConcurrencyLimiter("webhook-host",
                            _ => new ConcurrencyLimiterOptions { PermitLimit = 8, QueueLimit = 0 })
                        : RateLimitPartition.GetNoLimiter("other")));
            options.AddPolicy("callbacks", context => RateLimitPartition.GetFixedWindowLimiter(
                Partition(context.Connection.RemoteIpAddress),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 20, Window = callbackWindow, QueueLimit = 0 }));
            options.AddFixedWindowLimiter("health", policy =>
            {
                policy.PermitLimit = 3;
                policy.Window = TimeSpan.FromSeconds(1);
            });
        });
    }

    private static string Partition(IPAddress? address)
    {
        if (address == null)
        {
            return "local";
        }
        return address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork || address.IsIPv4MappedToIPv6
            ? address.MapToIPv4().ToString()
            : Convert.ToHexString(address.GetAddressBytes().AsSpan(0, 8));
    }

    private static System.Net.IPNetwork ParseProxy(string value)
    {
        if (value.Contains('/'))
        {
            var network = System.Net.IPNetwork.Parse(value);
            if (network.PrefixLength == 0 || network.BaseAddress.IsIPv4MappedToIPv6)
            {
                throw new InvalidOperationException("Use a dedicated IPv4 or IPv6 proxy subnet.");
            }
            return network;
        }
        var ip = IPAddress.Parse(value);
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }
        return new System.Net.IPNetwork(ip, ip.GetAddressBytes().Length * 8);
    }

    private static bool Secure(HttpContext context, System.Net.IPNetwork[] proxies)
    {
        var peer = context.Connection.RemoteIpAddress;
        if (proxies.Length == 0)
        {
            return context.Request.IsHttps;
        }
        var headers = context.Request.Headers;
        if (peer == null || !proxies.Any(network => network.Contains(peer.IsIPv4MappedToIPv6 ? peer.MapToIPv4() : peer)) ||
            headers["X-Forwarded-Proto"].ToString() != "https" ||
            !IPAddress.TryParse(headers["X-Forwarded-For"].ToString(), out var client))
        {
            return false;
        }
        context.Connection.RemoteIpAddress = client;
        context.Request.Scheme = "https";
        return true;
    }

    // Exception messages can hold callback data, so record only what identifies the fault.
    internal static void Report(HttpContext context, Exception error)
    {
        if (error is OperationCanceledException && context.RequestAborted.IsCancellationRequested)
        {
            return;
        }
        var state = (error as Npgsql.PostgresException ?? error.InnerException as Npgsql.PostgresException)?.SqlState;
        context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("MessageBridge.Webhooks.Failures").LogError(
            "Request {Reference} failed at {Method} {Route} ({FailureType}, cause {CauseType}, database state {DatabaseState}).",
            context.TraceIdentifier, context.Request.Method,
            (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "unmatched",
            error.GetType().Name, error.InnerException?.GetType().Name ?? "none", state ?? "none");
    }

    internal static void Protect(WebApplication app)
    {
        var localTest = app.Configuration.GetValue<bool>("Webhook:LocalHttp");
        var port = app.Configuration.GetValue("Webhook:ProbePort", 8091);
        var proxies = app.Configuration.GetSection("Webhook:TrustedProxies").Get<string[]>()?
            .Select(ParseProxy).ToArray() ?? [];
        if (port is < 1 or > 65535 || (localTest && proxies.Length > 0) ||
            app.Configuration.GetValue<bool>("ASPNETCORE_FORWARDEDHEADERS_ENABLED"))
        {
            throw new InvalidOperationException("Configure one webhook ingress mode and a valid private probe port.");
        }
        app.Use(async (context, next) =>
        {
            var response = context.Response;
            response.Headers.CacheControl = "no-store";
            response.Headers.XContentTypeOptions = "nosniff";
            var probe = context.Request.Path.StartsWithSegments("/health");
            try
            {
                if (probe != (context.Connection.LocalPort == port) || (!probe && !localTest && !Secure(context, proxies)))
                {
                    response.StatusCode = 404;
                    return;
                }
                await next();
            }
            catch (BadHttpRequestException e)
            {
                response.StatusCode = e.StatusCode;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Report(context, error);
                if (response.HasStarted)
                {
                    context.Abort();
                    return;
                }
                response.StatusCode = 503;
            }
            finally
            {
                if (!probe)
                {
                    Responses.Add(1, new KeyValuePair<string, object?>("status", response.StatusCode));
                }
            }
        });
    }
}
