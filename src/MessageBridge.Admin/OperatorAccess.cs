using MessageBridge.Application;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using MessageBridge.Contracts.V2;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.Infrastructure.Providers;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Sankrav.Identity.AspNetCore;

namespace MessageBridge.Admin;

internal sealed class OperatorAccess(MessageBridgeDbContext db, CatalogSettings settings,
    IdentityOperatorStore store, OperatorFederation federation, IConfiguration config, IDataProtectionProvider keys)
{
    private static readonly string[] MediaVariants = ["Image", "Attachment"];
    private string Cookie => settings.Sender.Mode == WhatsAppMode.MetaTest ? "__Host-mb-meta-session" : "__Host-mb-session";
    private readonly IDataProtector _protector = keys.CreateProtector("operator.federated.v2", settings.Scope, federation.Issuer);
    private static CookieOptions Options => new() { Secure = true, HttpOnly = true, SameSite = SameSiteMode.Strict, Path = "/" };
    private TimeProvider Clock => federation.Clock;
    internal string Portal => federation.Issuer;

    internal void Issue(HttpContext c, Guid id) =>
        c.Response.Cookies.Append(Cookie, _protector.Protect(id.ToString("N")), Options);

    // Keep only a protected reference to the verified intent. The SDK still owns the sign-in attempt.
    private sealed record RetryTicket(InvitationIntent Intent, string TabDigest, DateTimeOffset Until);
    private string RetryCookie => Cookie + "-join";

    private IDataProtector? RetryProtector(HttpContext c)
    {
        var name = c.RequestServices.GetRequiredService<IOptions<AntiforgeryOptions>>().Value.Cookie.Name;
        if (name == null || c.Request.Cookies[name] is not { Length: > 0 and <= 4096 } csrf)
        {
            return null;
        }
        var binding = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(csrf)));
        return _protector.CreateProtector("invitation.retry.v1", binding);
    }

    internal void RememberInvitation(HttpContext c, InvitationIntent intent, string tabDigest)
    {
        var protector = RetryProtector(c) ?? throw new CatalogError(403, "InvalidCSRF");
        var ticket = new RetryTicket(intent, tabDigest, Clock.GetUtcNow().AddMinutes(15));
        c.Response.Cookies.Append(RetryCookie, protector.Protect(JsonSerializer.Serialize(ticket)), Options);
    }

    internal InvitationIntent? RememberedInvitation(HttpContext c, string? tabDigest = null)
    {
        if (c.Request.Cookies[RetryCookie] is not { Length: > 0 and <= 2048 } value || RetryProtector(c) is not { } protector)
        {
            return null;
        }
        try
        {
            var retry = JsonSerializer.Deserialize<RetryTicket>(protector.Unprotect(value));
            return retry != null && retry.Until > Clock.GetUtcNow() && (tabDigest == null || retry.TabDigest == tabDigest)
                ? retry.Intent : null;
        }
        catch (Exception error) when (error is CryptographicException or JsonException)
        {
            return null;
        }
    }

    internal void ForgetInvitation(HttpContext c)
    {
        if (c.Request.Cookies.ContainsKey(RetryCookie))
        {
            c.Response.Cookies.Delete(RetryCookie, Options);
        }
    }

    private Guid? Handle(HttpContext c)
    {
        if (c.Request.Cookies[Cookie] is not { Length: > 0 and <= 1024 } protectedId)
        {
            return null;
        }
        try
        {
            return Guid.TryParseExact(_protector.Unprotect(protectedId), "N", out var id) ? id : null;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    internal async Task<OperatorSession?> ReadAsync(HttpContext c, OperationPolicyKind kind)
    {
        if (Handle(c) is not Guid id)
        {
            return null;
        }
        var ct = c.RequestAborted;
        var now = Clock.GetUtcNow();
        var access = await store.ReadAccessAsync(id, now, federation.Idle, ct);
        if (access == null)
        {
            c.Response.Cookies.Delete(Cookie, Options);
            var disabled = await db.Set<OperatorSession>().AsNoTracking()
                .Where(s => s.Id == id && s.Account.Scope == settings.Scope && !s.Account.Enabled)
                .Select(s => s.Account.Login).SingleOrDefaultAsync(ct);
            if (disabled != null)
            {
                await DeniedAsync(c, disabled);
                throw new CatalogError(403, "Account disabled");
            }
            return null;
        }
        var (session, gap) = access;
        if (gap && kind != OperationPolicyKind.CachedRead)
        {
            throw new CatalogError(503, "Identity reconciliation is pending.");
        }
        if (gap || kind != OperationPolicyKind.CachedRead || session.StatusVerifiedAt is not { } at ||
            at <= now.AddSeconds(-federation.Freshness) || at > now)
        {
            var status = await federation.CheckAsync(session.ProviderSubject!, session.ProviderSid!, ct);
            if (!await store.ApplyStatusAsync(id, status, Clock.GetUtcNow(), ct) ||
                await store.ReadAsync(id, Clock.GetUtcNow(), federation.Idle, ct) is not { } refreshed)
            {
                c.Response.Cookies.Delete(Cookie, Options);
                return null;
            }
            session = refreshed;
        }
        c.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, session.Account.Login),
            new Claim(ClaimTypes.NameIdentifier, session.Id.ToString())], "SankravIdentity"));
        return session;
    }

    internal async Task TouchAsync(OperatorSession session, CancellationToken ct)
    {
        var now = Clock.GetUtcNow();
        var threshold = TimeSpan.FromSeconds(Math.Min(60, federation.Idle.TotalSeconds / 4));
        if (session.LastSeen > now - threshold)
        {
            return;
        }
        await using var tx = await IdentityLock.BeginAsync(db, settings.Scope, ct);
        db.ChangeTracker.Clear();
        now = Clock.GetUtcNow();
        var active = await store.ReadAsync(session.Id, now, federation.Idle, ct);
        if (active == null)
        {
            throw new CatalogError(401, "Session ended.");
        }
        var row = await db.Set<OperatorSession>().SingleAsync(s => s.Id == session.Id, ct);
        if (row.LastSeen <= now - threshold)
        {
            row.LastSeen = now;
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    // Logout needs the old handle even after revocation. Invitation admission only excludes live sessions.
    internal async Task<bool> HasActiveSessionAsync(HttpContext c) =>
        Handle(c) is Guid id && await store.ReadAsync(id, Clock.GetUtcNow(), federation.Idle, c.RequestAborted) != null;

    internal async Task<Guid?> AttachForLogoutAsync(HttpContext c)
    {
        var id = Handle(c);
        var session = id.HasValue ? await store.ReadAsync(id.Value, Clock.GetUtcNow(), federation.Idle, c.RequestAborted) : null;
        if (session != null)
        {
            c.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, session.Account.Login),
                new Claim(ClaimTypes.NameIdentifier, session.Id.ToString())], "SankravIdentity"));
        }
        return id;
    }

    internal async Task<IResult> SignOutAsync(HttpContext c, IAntiforgery csrf)
    {
        var id = await AttachForLogoutAsync(c);
        if (!await csrf.IsRequestValidAsync(c))
        {
            return Results.Json(new { error = "InvalidCSRF" }, statusCode: 403);
        }
        ForgetInvitation(c);
        await c.CancelSankravIdentityAsync();
        var pending = id.HasValue && await store.LogoutAsync(id.Value, Clock.GetUtcNow(), c.RequestAborted);
        c.Response.Cookies.Delete(Cookie, Options);
        return Results.Ok(new { pending });
    }

    private void Audit(string actor, string action) => db.Add(new AuditEntry { Scope = settings.Scope, Actor = actor, Action = action });

    internal async Task DeniedAsync(HttpContext context, string? actor = null)
    {
        if (context.Request.Path.StartsWithSegments("/v1/team") ||
            context.Request.Path.StartsWithSegments("/v1/messages") || context.Request.Path.StartsWithSegments("/v1/usage") ||
            context.Request.Path.StartsWithSegments("/v1/statements") || context.Request.Path.StartsWithSegments("/v1/audit") ||
            context.Request.Path.StartsWithSegments("/v1/applications") ||
            context.Request.Path.StartsWithSegments("/v1/deliveries") || context.Request.Path.StartsWithSegments("/v1/identity"))
        {
            var operation = context.Request.Path.StartsWithSegments("/v1/identity") ? "identity rotation" :
                HttpMethods.IsGet(context.Request.Method) ? "read" : "change";
            Audit(actor ?? context.User.Identity?.Name ?? "unverified", "Denied " + operation);
            await db.SaveChangesAsync();
        }
    }

    internal async Task RejectAsync(OperatorAccount actor, OperationPolicyCatalog.Entry policy, CancellationToken ct)
    {
        db.Add(new AccessEvent
        {
            Scope = settings.Scope,
            ActorId = actor.Id,
            Actor = actor.Login,
            Role = actor.Role,
            At = Clock.GetUtcNow(),
            State = "Denied",
            Reason = policy.Method + " " + policy.Pattern
        });
        Audit(actor.Login, "Denied " + policy.Capability);
        await db.SaveChangesAsync(ct);
        throw new CatalogError(403, "PermissionDenied");
    }

    internal object Info(OperatorSession s, string? csrf) => s.Account.Role == "Admin" ? new
    {
        s.Account.Login,
        s.Account.Role,
        s.AccessVersion,
        Capabilities = OperatorPermissions.Names(s.Account.Role),
        SessionId = s.Id,
        AccountPortal = federation.Issuer,
        settings.Environment,
        settings.Scope,
        TestRecipient = TestMessages.Enabled(settings, config) ? "••••" + settings.Sender.AllowedTestRecipient[^4..] : null,
        TestMedia = MediaVariants.Where(v => UtilityWire.ValidId(config["Admin:TestFiles:" + v])).ToArray(),
        settings.ProviderWrites,
        settings.Locales,
        settings.Simulation,
        settings.MaxBytes,
        settings.FreshMinutes,
        Expires = s.ProviderExpires < s.Expires ? s.ProviderExpires : s.Expires,
        IdleExpires = s.LastSeen.Add(federation.Idle),
        csrf
    } : new
    {
        s.Account.Login,
        s.Account.Role,
        s.AccessVersion,
        Capabilities = OperatorPermissions.Names(s.Account.Role),
        SessionId = s.Id,
        AccountPortal = federation.Issuer,
        settings.Environment,
        settings.Scope,
        settings.ProviderWrites,
        settings.Locales,
        settings.Simulation,
        settings.MaxBytes,
        settings.FreshMinutes,
        Expires = s.ProviderExpires < s.Expires ? s.ProviderExpires : s.Expires,
        IdleExpires = s.LastSeen.Add(federation.Idle),
        csrf
    };
}
