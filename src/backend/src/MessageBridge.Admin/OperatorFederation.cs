using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using MessageBridge.Infrastructure.Providers;
using Microsoft.Extensions.Options;
using Sankrav.Identity.AspNetCore;
using Sankrav.Identity.Client;
using Sankrav.Identity.Contracts;

namespace MessageBridge.Admin;

internal sealed class AdminSecretSource(IConfiguration config, IOptions<IdentityClientOptions> settings) : IIdentityCredentialSource
{
    public async ValueTask<string> GetAsync(string reference, CancellationToken cancellationToken)
    {
        var allowed = settings.Value.CredentialReferences;
        if (reference != allowed.Redemption && reference != allowed.Status && reference != allowed.Signals && reference != allowed.Delivery
            && reference != allowed.Invitations)
        {
            throw new IdentityClientException("invalid_credential");
        }
        if (config["OperatorIdentity:SecretDirectory"] is not { Length: > 0 } directory)
        {
            throw new IdentityClientException("unavailable");
        }
        try
        {
            var path = Path.Combine(directory, reference);
            if (new FileInfo(path).Length is < 32 or > 1024)
            {
                throw new IdentityClientException("invalid_credential");
            }
            var secret = (await File.ReadAllTextAsync(path, cancellationToken)).TrimEnd('\n', '\r');
            return secret.Length >= 32 && !secret.Any(char.IsControl) ? secret : throw new IdentityClientException("invalid_credential");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IdentityClientException("unavailable");
        }
    }
}

internal sealed class OperatorFederation(
    OperatorProfile profile,
    IdentityOperatorStore store, IProductIdentityClient product, TimeProvider clock, IConfiguration config)
    : IIdentityCompletion, IIdentityInvitationCompletion
{
    private static readonly string[] Pages =
        ["/overview", "/applications", "/templates", "/test-send", "/usage", "/budgets", "/meta-rates", "/exceptions",
            "/people"];
    internal TimeProvider Clock => clock;
    internal TimeSpan Idle => TimeSpan.FromMinutes(Math.Clamp(config.GetValue("Admin:IdleMinutes", 30), 1, 240));
    internal string Issuer => profile.Issuer;
    internal bool SensitiveActionsPaused => config.GetValue<bool>("OperatorIdentity:SensitiveActionsPaused");
    internal int Freshness => profile.StatusFreshnessSeconds;

    internal static void Register(WebApplicationBuilder builder, CatalogSettings deployment)
    {
        var services = builder.Services;
        BrowserSecurity.AddAttemptLimits(services);
        PublisherIdentity.Register(builder, deployment, new IdentityWebRoutes(Pages, "/sign-in", "/sign-in"));
        services.AddScoped<IdentityOperatorStore>();
        services.AddScoped<OperatorAttemptStore>();
        services.AddScoped<IIdentityAttemptStore>(sp => sp.GetRequiredService<OperatorAttemptStore>());
        services.AddScoped<OperatorFederation>();
        services.AddScoped<IIdentityCompletion>(sp => sp.GetRequiredService<OperatorFederation>());
        services.AddScoped<IIdentityInvitationCompletion>(sp => sp.GetRequiredService<OperatorFederation>());
        services.AddScoped<OperationProofs>();
        services.AddScoped<IdentityProvisioning>();
        services.AddScoped<IIdentityInbox, IdentityInbox>();
        services.AddIdentityReconciliation();
    }

    internal static bool Matches(IdentityClientOptions options, CatalogSettings settings)
    {
        var product = settings.Sender.Mode switch
        {
            WhatsAppMode.Simulated => "messages-sim",
            WhatsAppMode.MetaTest => "messages-metatest",
            WhatsAppMode.MetaDev when settings.Environment == "dev" => "messages-dev",
            WhatsAppMode.MetaLive => "messages",
            _ => ""
        };
        return product.Length > 0 && options.Product == product && options.ClientId.StartsWith(product + "-web-", StringComparison.Ordinal)
            && options.RequiredMethods.Contains("mfa", StringComparer.Ordinal) && options.LogoutReturnPath == "/auth/logout-callback"
            && (settings.Sender.Mode != WhatsAppMode.MetaDev ||
                (options.ClientId == "messages-dev-web-dev" && options.ReceiverOrigin != null &&
                 !string.Equals(options.ReceiverOrigin, options.PublicOrigin, StringComparison.OrdinalIgnoreCase) &&
                 Hosted(options.Issuer) && Hosted(options.PublicOrigin) && Hosted(options.ReceiverOrigin)))
            && (settings.Sender.Mode != WhatsAppMode.MetaLive
                || (options.ClientId == "messages-web-production" && options.ReceiverOrigin != null
                    && !string.Equals(options.ReceiverOrigin, options.PublicOrigin, StringComparison.OrdinalIgnoreCase)
                    && Hosted(options.Issuer) && Hosted(options.PublicOrigin) && Hosted(options.ReceiverOrigin)));
    }

    private static bool Hosted(string origin) =>
        Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri.IsDefaultPort
        && !uri.Host.EndsWith(".test", StringComparison.OrdinalIgnoreCase);

    internal async Task<IdentityStatus> CheckAsync(string subject, string sid, CancellationToken ct)
    {
        var result = await product.CheckAsync(new StatusRequest([new(subject, sid)]), ct);
        var item = result.Items.Single();
        return new IdentityStatus(item.Active, item.Revision ?? 0, item.ContactVersion ?? 0,
            DateTimeOffset.FromUnixTimeSeconds(item.ExpiresAt ?? 0), result.EvaluatedAtUtc);
    }

    private async Task<IdentityStatus?> RecheckAsync(IdentityLogin auth, CancellationToken ct)
    {
        try
        {
            return await CheckAsync(auth.Subject, auth.Sid, ct);
        }
        catch (Exception error) when (error is IdentityClientException or IOException or HttpRequestException or TimeoutException)
        {
            // The binding is already committed. Continue with normal sign-in when verification recovers.
            return null;
        }
    }

    public Task<IResult> CompleteAsync(HttpContext context, IdentityResult verified, string returnPage, CancellationToken ct) =>
        CompleteAsync(context, verified, returnPage, null, ct);

    public Task<IResult> CompleteInvitationAsync(
        HttpContext context, IdentityResult verified, InvitationHandoff handoff, CancellationToken ct) =>
        CompleteAsync(context, verified, "/join", handoff, ct);

    private async Task<IResult> CompleteAsync(HttpContext context, IdentityResult verified, string returnPage,
        InvitationHandoff? handoff, CancellationToken ct)
    {
        if (config.GetValue<bool>("OperatorIdentity:AdmissionPaused"))
        {
            return Results.Json(new { error = "Access is paused.", accessUnavailable = true }, statusCode: 503);
        }
        var attempt = context.RequestServices.GetRequiredService<OperatorAttemptStore>().CompletedAttemptId;
        var joining = returnPage == "/join";
        var access = context.RequestServices.GetRequiredService<OperatorAccess>();
        if (joining != (handoff != null) || joining && await access.HasActiveSessionAsync(context))
        {
            return Results.Ok(new { outcome = "denied", returnPage });
        }
        if (attempt is null || verified.Iss != Issuer || verified.Aud != profile.ClientId || !verified.Amr.Contains("mfa"))
        {
            return Results.Unauthorized();
        }
        var auth = new IdentityLogin(verified.Iss, profile.Product, verified.Aud, verified.Sub, verified.Sid,
            verified.SecurityRevision, DateTimeOffset.FromUnixTimeSeconds(verified.AuthTime), verified.Amr, attempt);
        var assigned = context.RequestServices.GetService<AssignedIdentity>();
        if (assigned != null)
        {
            auth = auth with { AssignmentGeneration = assigned.RequireCurrent().Generation };
        }
        if (handoff != null)
        {
            var proof = await ResolveAsync(context, auth, handoff, ct);
            if (proof == null)
            {
                return Results.Ok(new { outcome = "denied", returnPage });
            }
            auth = auth with { Invitation = proof };
        }
        var status = await CheckAsync(verified.Sub, verified.Sid, ct);
        if (auth.Invitation != null && status.ContactVersion != auth.Invitation.ContactVersion)
        {
            return Results.Ok(new { outcome = "denied", returnPage });
        }
        var lifetime = TimeSpan.FromMinutes(Math.Clamp(config.GetValue("Admin:AbsoluteMinutes", 480), 1, 1440));
        var decision = joining
            ? await store.JoinAsync(auth, status, lifetime, token => RecheckAsync(auth, token), ct,
                context.RequestServices.GetRequiredService<IdentityWorkWakeup>().Notify)
            : await store.EstablishAsync(auth, status, clock.GetUtcNow(), lifetime, ct);
        assigned?.RequireCurrent();
        if (assigned != null && decision.Outcome is "verified" or "provisioning")
        {
            context.RequestServices.GetRequiredService<IdentityWorkWakeup>().Notify();
        }
        if (decision.Outcome == "approved" && decision.SessionId.HasValue)
        {
            if (assigned != null)
            {
                context.RequestServices.GetRequiredService<PublisherSignIns>().Record(assigned.RequireCurrent().Generation);
                context.RequestServices.GetRequiredService<IdentityWorkWakeup>().Notify();
            }
            access.Issue(context, decision.SessionId.Value);
            return Results.Ok(new { outcome = "authenticated", returnPage = joining ? "/templates" : returnPage });
        }
        return Results.Ok(new
        {
            outcome = decision.Outcome == "unavailable" ? "retry" : decision.Outcome,
            reference = decision.RequestId,
            returnPage
        });
    }

    private async Task<VerifiedOffer?> ResolveAsync(HttpContext c, IdentityLogin login, InvitationHandoff handoff, CancellationToken ct)
    {
        var lookup = handoff.Invitation;
        var offer = lookup.Offer;
        var intent = new InvitationIntent(offer.InvitationId, offer.Version, lookup.ChallengeId);
        var settings = c.RequestServices.GetRequiredService<CatalogSettings>();
        if (offer.Workspace != settings.Scope ||
            !await c.RequestServices.GetRequiredService<InvitationService>().CanStartAsync(intent, ct))
        {
            return null;
        }
        try
        {
            var client = c.RequestServices.GetRequiredService<IInvitationClient>();
            var evidence = await client.ResolveAsync(new ResolveInvitation(handoff, login.Subject, login.Sid, login.Revision), ct);
            return evidence.Invitation == lookup && evidence.Subject == login.Subject && evidence.Sid == login.Sid
                && evidence.Issuer == login.Issuer && evidence.SecurityRevision == login.Revision && evidence.Expires > Clock.GetUtcNow()
                ? new VerifiedOffer(intent, offer.Workspace, evidence.Expires, evidence.ContactVersion) : null;
        }
        catch (IdentityClientException error) when (error.StatusCode == 409)
        {
            return null;
        }
    }
}
