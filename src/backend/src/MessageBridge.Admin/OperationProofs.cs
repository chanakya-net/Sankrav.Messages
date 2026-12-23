using System.Security.Cryptography;
using System.Text;
using MessageBridge.Application;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Admin;

internal sealed record PrepareOperation(string Method, string Target, string? Body, Guid RequestId);

internal sealed class OperationProofs(
    MessageBridgeDbContext db, CatalogSettings settings, IdentityOperatorStore store, OperatorFederation federation)
{
    private sealed record Authorization(Guid Session, string Hash, string Digest, string Request);
    private Authorization? _authorization;
    private Guid _sessionId;
    private string? _role;
    private Capability _capability;
    private bool _consumed;
    private DateTimeOffset Now => federation.Clock.GetUtcNow();

    private const int MfaWindowMinutes = 30;

    private static bool Fresh(OperatorSession session, DateTimeOffset now) =>
        session.AuthenticationMethods.Contains("mfa") && EffectiveAuthTime(session) > now.AddMinutes(-MfaWindowMinutes)
        && session.AuthTime <= now.AddSeconds(60);

    private static DateTimeOffset? EffectiveAuthTime(OperatorSession session) =>
        session.AuthTime > session.Issued ? session.Issued : session.AuthTime;

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string Digest(string method, string path, string? body) => Hash($"{method}\n{path}\n{body}");

    internal async Task<IResult> PrepareAsync(HttpContext c, PrepareOperation input)
    {
        var session = (OperatorSession)c.Items[typeof(OperatorSession)]!;
        if (input.RequestId == Guid.Empty || input.Method is not ("GET" or "POST" or "PUT" or "DELETE" or "PATCH") ||
            input.Target is not { Length: > 0 and <= 4096 } || input.Body?.Length > 16 * 1024 * 1024 ||
            (input.Method == "GET" && !string.IsNullOrEmpty(input.Body)) ||
            OperationPolicyCatalog.Resolve(input.Method, input.Target) is not { } target)
        {
            throw new CatalogError(400, "Invalid operation.");
        }
        if (!OperatorPermissions.Allows(session.Account.Role, target.Capability))
        {
            await c.RequestServices.GetRequiredService<OperatorAccess>().RejectAsync(session.Account, target, c.RequestAborted);
        }
        if (target.Kind != OperationPolicyKind.FreshProof)
        {
            throw new CatalogError(400, "Invalid operation.");
        }
        await using var tx = await IdentityLock.BeginAsync(db, settings.Scope, c.RequestAborted);
        var now = Now;
        if (federation.SensitiveActionsPaused)
        {
            throw new CatalogError(503, "Sensitive actions are paused.");
        }
        if (!Fresh(session, now))
        {
            throw new CatalogError(409, "ReauthenticationRequired");
        }
        if (!await store.ValidateForCommitAsync(session.Id, now, federation.Idle, c.RequestAborted, session.Account.Role))
        {
            throw new CatalogError(403, "Session changed.");
        }
        var grant = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var expires = new[] { now.AddSeconds(120), EffectiveAuthTime(session)!.Value.AddMinutes(MfaWindowMinutes), session.Expires,
            session.ProviderExpires!.Value }.Min();
        var digest = Digest(input.Method, input.Target, input.Body);
        db.Add(new IdentityProof
        {
            Scope = settings.Scope,
            HandleHash = Hash(grant),
            SessionId = session.Id,
            LinkGeneration = session.LinkGeneration!.Value,
            SecurityRevision = session.SecurityRevision!.Value,
            Operation = input.Method,
            InputDigest = digest,
            ResourceVersion = digest,
            RequestId = input.RequestId.ToString("D"),
            Expires = expires
        });
        await db.SaveChangesAsync(c.RequestAborted);
        await tx.CommitAsync(c.RequestAborted);
        return Results.Ok(new { grant, expires });
    }

    internal async Task AuthorizeAsync(HttpContext c, OperatorSession session, OperationPolicyCatalog.Entry policy)
    {
        _sessionId = session.Id;
        _role = session.Account.Role;
        _capability = policy.Capability;
        if (!OperatorPermissions.Allows(_role, _capability))
        {
            throw new CatalogError(403, "PermissionDenied");
        }
        if (policy.Kind == OperationPolicyKind.FreshProof)
        {
            if (federation.SensitiveActionsPaused)
            {
                throw new CatalogError(503, "Sensitive actions are paused.");
            }
            var request = c.Request;
            var token = request.Headers["X-Operation-Proof"].ToString();
            var target = c.Features.Get<IHttpRequestFeature>()?.RawTarget;
            if (string.IsNullOrEmpty(target))
            {
                target = request.Path.ToUriComponent() + request.QueryString.ToUriComponent();
            }
            if (!Fresh(session, Now) || token.Length != 43 ||
                !Guid.TryParseExact(request.Headers["X-Operation-Id"].ToString(), "D", out var id) ||
                request.Headers.TryGetValue("Idempotency-Key", out var key) && key.ToString() != id.ToString("D") ||
                OperationPolicyCatalog.Resolve(request.Method, target) != policy)
            {
                throw new CatalogError(403, "Operation proof required.");
            }
            var digest = Digest(request.Method, target, await ReadBodyAsync(request, c.RequestAborted));
            _authorization = new(session.Id, Hash(token), digest, id.ToString("D"));
            if (!await Matching(_authorization, Now).AnyAsync(c.RequestAborted))
            {
                throw new CatalogError(403, "Invalid or expired operation proof.");
            }
        }
        db.CheckOperatorCommit = CheckAsync;
        if (HttpMethods.IsGet(c.Request.Method))
        {
            await FinishAsync(c.RequestAborted);
        }
    }

    private static async Task<string?> ReadBodyAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength is 0 || HttpMethods.IsGet(request.Method))
        {
            return null;
        }
        if (!request.Body.CanSeek)
        {
            throw new CatalogError(400, "Unverifiable operation.");
        }
        request.Body.Position = 0;
        using var reader = new StreamReader(request.Body, new UTF8Encoding(false, true), false, leaveOpen: true);
        return await reader.ReadToEndAsync(ct);
    }

    private IQueryable<IdentityProof> Matching(Authorization auth, DateTimeOffset now) =>
        db.Set<IdentityProof>().Where(p => p.Scope == settings.Scope && p.SessionId == auth.Session &&
            p.HandleHash == auth.Hash && p.InputDigest == auth.Digest && p.RequestId == auth.Request &&
            p.Consumed == null && p.Expires > now);

    private async Task CheckAsync(CancellationToken ct)
    {
        var now = Now;
        if (!OperatorPermissions.Allows(_role, _capability) ||
            !await store.ValidateForCommitAsync(_sessionId, now, federation.Idle, ct, _role))
        {
            throw new CatalogError(403, "Access changed before commit.");
        }
        now = Now;
        if (!_consumed && _authorization != null)
        {
            var proof = await Matching(_authorization, now).SingleOrDefaultAsync(ct)
                ?? throw new CatalogError(403, "Operation proof expired or was already used.");
            proof.Consumed = now;
            _consumed = true;
        }
    }

    internal async Task FinishAsync(CancellationToken ct)
    {
        if (_authorization == null || _consumed)
        {
            return;
        }
        // A sensitive read or a successful no-op has no business SaveChanges call.
        await using var tx = await IdentityLock.BeginAsync(db, settings.Scope, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }
}
