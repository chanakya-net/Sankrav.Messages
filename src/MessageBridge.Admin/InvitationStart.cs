using System.Text.Json;
using System.Text.Json.Serialization;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using Sankrav.Identity.AspNetCore;
using Sankrav.Identity.Client;

namespace MessageBridge.Admin;

// The SDK owns the challenge. Only a local, nonsecret intent follows its attempt into storage.
internal static class InvitationStart
{
    private const string Header = "X-Messaging-Invitation";
    private const string Start = "/auth/identity/start";
    private const int Maximum = 2048;
    private static readonly JsonSerializerOptions Strict = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        PropertyNameCaseInsensitive = false,
        AllowDuplicateProperties = false
    };

    internal static async Task BindAsync(HttpContext context, RequestDelegate next)
    {
        var request = context.Request;
        var supplied = request.Headers.TryGetValue(Header, out var credentials);
        if (supplied)
        {
            request.Headers.Remove(Header);
        }
        if (HttpMethods.IsPost(request.Method) && request.Path.StartsWithSegments(Start))
        {
            if (!request.Headers.ContainsKey("X-CSRF") ||
                !await context.RequestServices.GetRequiredService<IAntiforgery>().IsRequestValidAsync(context))
            {
                throw new CatalogError(403, "InvalidCSRF");
            }
            var attempts = context.RequestServices.GetRequiredService<OperatorAttemptStore>();
            attempts.Started = context.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
            var input = await ReadAsync(request, context.RequestAborted);
            if (input.ReturnPage == "/join" || supplied)
            {
                if (credentials is not [string { Length: > 0 and <= 128 } credential]
                    || input.ReturnPage != "/join" || !input.ForceFresh
                    || !ExactStart(context))
                {
                    throw Invalid();
                }
                attempts.Invitation = await VerifyAsync(context, credential, input.TabDigest);
            }
            else
            {
                context.RequestServices.GetRequiredService<OperatorAccess>().ForgetInvitation(context);
            }
        }
        else if (supplied)
        {
            throw Invalid();
        }
        await next(context);
    }

    internal static async Task<bool> CanResumeAsync(HttpContext context, OperatorAccess access)
    {
        if (access.RememberedInvitation(context) is not { } intent || await access.HasActiveSessionAsync(context))
        {
            return false;
        }
        try
        {
            var invitations = context.RequestServices.GetRequiredService<InvitationService>();
            return await invitations.ResumeAsync(intent, context.RequestAborted) != null;
        }
        catch (CatalogError error) when (error.Status == 503)
        {
            // A redemption pause must not block ordinary sign-in.
            return false;
        }
    }

    private static bool ExactStart(HttpContext context)
    {
        var raw = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
        return context.Request.Path.Value == Start && !context.Request.QueryString.HasValue
            && (string.IsNullOrEmpty(raw) || raw == Start);
    }

    private static async Task<InvitationIntent> VerifyAsync(HttpContext context, string credential, string tabDigest)
    {
        var request = context.Request;
        var services = context.RequestServices;
        var origin = services.GetRequiredService<IOptions<IdentityClientOptions>>().Value.PublicOrigin;
        if (request.PathBase.HasValue || !string.Equals(origin, "https://" + request.Host, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(request.Headers.Origin, origin, StringComparison.OrdinalIgnoreCase))
        {
            throw new CatalogError(403, "InvalidCSRF");
        }
        var access = services.GetRequiredService<OperatorAccess>();
        if (await access.HasActiveSessionAsync(context))
        {
            access.ForgetInvitation(context);
            throw new CatalogError(409, "Sign out before accepting the invitation.");
        }
        var invitations = services.GetRequiredService<InvitationService>();
        if (credential == "resume")
        {
            var remembered = access.RememberedInvitation(context, tabDigest) ?? throw Invalid();
            if (await invitations.ResumeAsync(remembered, context.RequestAborted) is { } validated)
            {
                // Do not extend the absolute retry deadline. Only the original link can issue a new ticket.
                return validated;
            }
            access.ForgetInvitation(context);
            throw Invalid();
        }
        var source = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var verified = await invitations.VerifyAsync(credential, source, context.RequestAborted);
        if (verified == null)
        {
            access.ForgetInvitation(context);
            throw Invalid();
        }
        access.RememberInvitation(context, verified, tabDigest);
        return verified;
    }

    private static CatalogError Invalid() => new(400, "Invitation unavailable. Reopen your latest private link or request a replacement.");

    private static async Task<StartIdentity> ReadAsync(HttpRequest request, CancellationToken ct)
    {
        if (!request.HasJsonContentType() || request.ContentLength is <= 0 or > Maximum)
        {
            throw new CatalogError(400, "Invalid sign-in request.");
        }
        request.EnableBuffering(Maximum + 1, Maximum + 1);
        var buffer = new byte[Maximum + 1];
        var count = await request.Body.ReadAtLeastAsync(buffer, buffer.Length, false, ct);
        request.Body.Position = 0;
        if (count > Maximum || JsonSerializer.Deserialize<StartIdentity>(buffer.AsSpan(0, count), Strict) is not { } start
            || start.TabDigest is not { Length: 43 } || !start.TabDigest.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
        {
            throw new CatalogError(400, "Invalid sign-in request.");
        }
        return start;
    }
}
