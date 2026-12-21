using System.Text.Json;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using Microsoft.AspNetCore.Antiforgery;
using Sankrav.Identity.AspNetCore;
using Sankrav.Identity.Contracts;

namespace MessageBridge.Admin;

internal static class InvitationStart
{
    private const string Route = "/auth/identity/invitation";

    internal static async Task BindAsync(HttpContext context, RequestDelegate next)
    {
        var request = context.Request;
        if (request.Headers.Remove("X-Messaging-Invitation"))
        {
            throw Invalid();
        }
        if (HttpMethods.IsPost(request.Method) && (request.Path.StartsWithSegments(Route)
            || request.Path.StartsWithSegments("/auth/identity/start")))
        {
            var services = context.RequestServices;
            if (!request.Headers.ContainsKey("X-CSRF") ||
                !await services.GetRequiredService<IAntiforgery>().IsRequestValidAsync(context))
            {
                throw new CatalogError(403, "InvalidCSRF");
            }
            var attempts = services.GetRequiredService<OperatorAttemptStore>();
            attempts.Started = services.GetRequiredService<TimeProvider>().GetUtcNow();
            if (request.Path.StartsWithSegments(Route))
            {
                attempts.Invitation = await ReadAsync(context);
            }
        }
        await next(context);
    }

    private static CatalogError Invalid() => new(400, "Invitation unavailable. Reopen your latest private invitation.");

    private static async Task<InvitationIntent> ReadAsync(HttpContext context)
    {
        var request = context.Request;
        if (request.Path.Value != Route || request.QueryString.HasValue || !request.HasJsonContentType()
            || request.ContentLength is <= 0 or > 2048)
        {
            throw Invalid();
        }
        if (await context.RequestServices.GetRequiredService<OperatorAccess>().HasActiveSessionAsync(context))
        {
            throw new CatalogError(409, "Sign out before joining.");
        }
        request.EnableBuffering(2049, 2049);
        var buffer = new byte[2049];
        var count = await request.Body.ReadAtLeastAsync(buffer, buffer.Length, false, context.RequestAborted);
        request.Body.Position = 0;
        if (count > 2048 || JsonSerializer.Deserialize<StartInvitation>(buffer.AsSpan(0, count), JsonSerializerOptions.Web)
            is not { } input || !InvitationHandoff.TryDecode(input.Handoff, out var handoff))
        {
            throw Invalid();
        }
        var lookup = handoff.Invitation;
        var settings = context.RequestServices.GetRequiredService<CatalogSettings>();
        var intent = new InvitationIntent(lookup.Offer.InvitationId, lookup.Offer.Version, lookup.ChallengeId);
        var service = context.RequestServices.GetRequiredService<InvitationService>();
        return lookup.Offer.Workspace == settings.Scope && await service.CanStartAsync(intent, context.RequestAborted)
            ? intent : throw Invalid();
    }
}
