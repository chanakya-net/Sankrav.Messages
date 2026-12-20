using MessageBridge.Infrastructure.Catalog;
using Microsoft.AspNetCore.Antiforgery;

namespace MessageBridge.Admin;

internal static class AccessRoutes
{
    internal static void MapAccess(this WebApplication app)
    {
        app.MapGet("/auth/start", (HttpContext c, IAntiforgery xsrf, CatalogSettings config, OperatorAccess access) =>
            Results.Ok(new { config.Environment, accountPortal = access.Portal, csrf = xsrf.GetAndStoreTokens(c).RequestToken }));
        app.MapGet("/auth/logout-start", async (HttpContext c, OperatorAccess access, IAntiforgery xsrf) =>
        {
            await access.AttachForLogoutAsync(c);
            return Results.Ok(new { csrf = xsrf.GetAndStoreTokens(c).RequestToken });
        });
        app.MapPost("/auth/sign-out", (HttpContext c, OperatorAccess access, IAntiforgery xsrf) => access.SignOutAsync(c, xsrf));
        app.MapPost("/v1/session/activity", () => Results.NoContent()).AddEndpointFilter(Protect);
        app.MapPost("/v1/session/proofs", (HttpContext c, PrepareOperation request, OperationProofs proofs) =>
            proofs.PrepareAsync(c, request)).AddEndpointFilter(Protect);
        app.MapGet("/v1/session", async (HttpContext c, OperatorAccess access, IAntiforgery xsrf) =>
            await access.ReadAsync(c, OperationPolicyKind.CachedRead) is { } s
                ? Results.Ok(access.Info(s, xsrf.GetAndStoreTokens(c).RequestToken))
                : Results.Json(new { error = "Sign in required." }, statusCode: 401));
    }

    internal static async ValueTask<object?> Protect(EndpointFilterInvocationContext call, EndpointFilterDelegate next)
    {
        var c = call.HttpContext;
        var access = c.RequestServices.GetRequiredService<OperatorAccess>();
        var policy = OperationPolicyCatalog.Classify(c);
        if (!policy.HasValue)
        {
            return Results.Json(new { error = "Operation unavailable." }, statusCode: 403);
        }
        var session = await access.ReadAsync(c, policy.Value);
        if (session == null)
        {
            await access.DeniedAsync(c);
            return Results.Json(new { error = "Sign in required." }, statusCode: 401);
        }
        if (!HttpMethods.IsGet(c.Request.Method) && !await c.RequestServices.GetRequiredService<IAntiforgery>().IsRequestValidAsync(c))
        {
            await access.DeniedAsync(c);
            return Results.Json(new { error = "InvalidCSRF" }, statusCode: 403);
        }
        if (c.Request.Headers["X-Activity"] == "user")
        {
            await access.TouchAsync(session, c.RequestAborted);
        }
        c.Items[typeof(OperatorSession)] = session;
        if (c.Request.Path == "/v1/session/proofs" || policy == OperationPolicyKind.CachedRead)
        {
            return await next(call);
        }
        var proofs = c.RequestServices.GetRequiredService<OperationProofs>();
        await proofs.AuthorizeAsync(c, session, policy.Value);
        var response = await next(call);
        await proofs.FinishAsync(c.RequestAborted);
        return response;
    }
}
