using System.Threading.RateLimiting;

namespace MessageBridge.Admin;

internal static class BrowserSecurity
{
    internal static void AddAttemptLimits(IServiceCollection services) => services.AddRateLimiter(options =>
    {
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
            context.Request.Path.StartsWithSegments("/auth/identity/start")
                ? RateLimitPartition.GetFixedWindowLimiter(context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions { Window = TimeSpan.FromMinutes(1), PermitLimit = 30, QueueLimit = 0 })
                : RateLimitPartition.GetNoLimiter("unlimited"));
    });

    internal static void Install(WebApplication app)
    {
        app.UseRateLimiter();
        app.Use(async (context, next) =>
        {
            var response = context.Response;
            response.Headers.CacheControl = "no-cache, no-store";
            response.Headers.ContentSecurityPolicy = "default-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
            response.Headers["Referrer-Policy"] = "no-referrer";
            response.Headers.XContentTypeOptions = "nosniff";
            var receiver = app.Configuration.GetValue<int>("OperatorIdentity:ReceiverPort");
            var privatePath = context.Request.Path.StartsWithSegments("/internal/identity");
            if (privatePath != (receiver > 0 && context.Connection.LocalPort == receiver))
            {
                response.StatusCode = 404;
                return;
            }
            if (!context.Request.IsHttps)
            {
                response.StatusCode = 400;
                return;
            }
            if (context.Request.Path.StartsWithSegments("/v1") && !HttpMethods.IsGet(context.Request.Method))
            {
                context.Request.EnableBuffering(bufferThreshold: 64 * 1024, bufferLimit: 32 * 1024 * 1024);
            }
            await Failures.RunAsync(context, next);
        });
    }
}
