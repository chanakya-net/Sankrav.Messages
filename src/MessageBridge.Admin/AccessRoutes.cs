using MessageBridge.Application;
using MessageBridge.Infrastructure.Catalog;
using Microsoft.AspNetCore.Antiforgery;

namespace MessageBridge.Admin;

internal static class AccessRoutes
{
    internal static void MapAccess(this WebApplication app)
    {
        app.MapGet("/auth/start", async (HttpContext c, IAntiforgery xsrf, CatalogSettings settings, OperatorAccess access,
            IConfiguration config) => Results.Ok(new
            {
                settings.Environment,
                accountPortal = access.Portal,
                csrf = xsrf.GetAndStoreTokens(c).RequestToken,
                resumeInvitation = await InvitationStart.CanResumeAsync(c, access),
                localInbox = TeamApi.LocalInbox(config, settings)
            }));
        app.MapGet("/auth/logout-start", async (HttpContext c, OperatorAccess access, IAntiforgery xsrf) =>
        {
            await access.AttachForLogoutAsync(c);
            return Results.Ok(new { csrf = xsrf.GetAndStoreTokens(c).RequestToken });
        });
        app.MapPost("/auth/sign-out", (HttpContext c, OperatorAccess access, IAntiforgery xsrf) => access.SignOutAsync(c, xsrf));
        app.MapPost("/v1/session/activity", () => Results.NoContent()).AddEndpointFilter(Protect);
        app.MapPost("/v1/session/proofs", (HttpContext c, PrepareOperation request, OperationProofs proofs) =>
            proofs.PrepareAsync(c, request)).AddEndpointFilter(Protect);
        app.MapGet("/v1/session", Session).AddEndpointFilter(Protect);
    }

    private static IResult Session(HttpContext c, OperatorAccess access, IAntiforgery xsrf)
    {
        var session = (OperatorSession)c.Items[typeof(OperatorSession)]!;
        return Results.Ok(access.Info(session, xsrf.GetAndStoreTokens(c).RequestToken));
    }

    // Endpoint filters run after parameter binding. Reject forbidden requests before parsing any business input.
    internal static async Task RequirePermissionAsync(HttpContext c, RequestDelegate next)
    {
        if (!c.Request.Path.StartsWithSegments("/v1") || c.GetEndpoint() is not RouteEndpoint)
        {
            await next(c);
            return;
        }
        var access = c.RequestServices.GetRequiredService<OperatorAccess>();
        var policy = OperationPolicyCatalog.Classify(c);
        if (policy == null)
        {
            throw new CatalogError(403, "Operation unavailable.");
        }
        var session = await access.ReadAsync(c, policy.Kind);
        if (session == null)
        {
            await access.DeniedAsync(c);
            throw new CatalogError(401, "Sign in required.");
        }
        if (!OperatorPermissions.Allows(session.Account.Role, policy.Capability))
        {
            await access.RejectAsync(session.Account, policy, c.RequestAborted);
        }
        c.Items[typeof(OperatorSession)] = session;
        c.Items[typeof(OperationPolicyCatalog.Entry)] = policy;
        await next(c);
    }

    internal static async ValueTask<object?> Protect(EndpointFilterInvocationContext call, EndpointFilterDelegate next)
    {
        var c = call.HttpContext;
        var access = c.RequestServices.GetRequiredService<OperatorAccess>();
        if (c.Items[typeof(OperatorSession)] is not OperatorSession session
            || c.Items[typeof(OperationPolicyCatalog.Entry)] is not OperationPolicyCatalog.Entry policy
            || policy != OperationPolicyCatalog.Classify(c) || !OperatorPermissions.Allows(session.Account.Role, policy.Capability))
        {
            throw new CatalogError(403, "PermissionDenied");
        }
        if (!HttpMethods.IsGet(c.Request.Method) && !await c.RequestServices.GetRequiredService<IAntiforgery>().IsRequestValidAsync(c))
        {
            await access.DeniedAsync(c);
            return Results.Json(new { error = "InvalidCSRF" }, statusCode: 403);
        }
        if (policy.Pattern != "/v1/session" && c.Request.Headers["X-Activity"] == "user")
        {
            await access.TouchAsync(session, c.RequestAborted);
        }
        if (policy.Pattern == "/v1/session/proofs" || policy.Kind == OperationPolicyKind.CachedRead)
        {
            return await next(call);
        }
        var proofs = c.RequestServices.GetRequiredService<OperationProofs>();
        await proofs.AuthorizeAsync(c, session, policy);
        var response = await next(call);
        await proofs.FinishAsync(c.RequestAborted);
        return response;
    }
}
