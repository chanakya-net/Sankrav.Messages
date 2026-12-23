using System.Text.RegularExpressions;
using System.Threading.RateLimiting;

namespace MessageBridge.Admin;

internal static partial class BrowserSecurity
{
    [GeneratedRegex(@"^/(?:main|chunk|styles)-[A-Za-z0-9_-]{8}\.(?:js|css)$", RegexOptions.CultureInvariant)]
    private static partial Regex HashedBundlePattern();

    internal static void AddAttemptLimits(IServiceCollection services) => services.AddRateLimiter(options =>
    {
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
            context.Request.Path.StartsWithSegments("/auth/identity/start") ||
            context.Request.Path.StartsWithSegments("/auth/identity/invitation")
                ? RateLimitPartition.GetFixedWindowLimiter(context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions { Window = TimeSpan.FromMinutes(1), PermitLimit = 30, QueueLimit = 0 })
                : RateLimitPartition.GetNoLimiter("unlimited"));
    });

    internal static void Install(WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            var response = context.Response;
            response.Headers.CacheControl = "no-cache, no-store";
            response.Headers.ContentSecurityPolicy = "default-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
            response.Headers["Referrer-Policy"] = "no-referrer";
            response.Headers.XContentTypeOptions = "nosniff";
            await next();
        });
        app.UseRateLimiter();
        app.Use(async (context, next) =>
        {
            var response = context.Response;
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
        if (app.Services.GetService<Sankrav.Identity.Client.IdentityRuntime>() != null)
        {
            app.Use(PublisherIdentity.GuardAsync);
        }
        app.Use(InvitationStart.BindAsync);
        app.Use(AccessRoutes.RequirePermissionAsync);
    }

    internal static bool IsHashedBundle(PathString path) =>
        path.HasValue && HashedBundlePattern().IsMatch(path.Value);

    internal static bool IsCacheableStaticResource(PathString path) =>
        path.StartsWithSegments("/fonts")
        || path.StartsWithSegments("/brand")
        || path.StartsWithSegments("/icons");

    internal static string StaticCacheControl(PathString path)
    {
        if (IsHashedBundle(path))
        {
            return "public, max-age=31536000, immutable";
        }
        if (IsCacheableStaticResource(path))
        {
            return "public, max-age=604800";
        }
        return "no-cache, no-store";
    }
}
