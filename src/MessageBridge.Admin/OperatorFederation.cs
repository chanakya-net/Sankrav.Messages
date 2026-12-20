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
        if (reference != allowed.Redemption && reference != allowed.Status && reference != allowed.Signals && reference != allowed.Delivery)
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
    IOptions<IdentityClientOptions> options,
    IdentityOperatorStore store, IProductIdentityClient product, TimeProvider clock, IConfiguration config)
    : IIdentityCompletion
{
    private static readonly string[] Pages =
        ["/overview", "/applications", "/templates", "/usage", "/budgets", "/exceptions", "/people", "/join"];
    internal TimeProvider Clock => clock;
    internal TimeSpan Idle => TimeSpan.FromMinutes(Math.Clamp(config.GetValue("Admin:IdleMinutes", 30), 1, 240));
    internal string Issuer => options.Value.Issuer;
    internal bool SensitiveActionsPaused => config.GetValue<bool>("OperatorIdentity:SensitiveActionsPaused");
    internal int Freshness => options.Value.StatusFreshnessSeconds;

    internal static void Register(WebApplicationBuilder builder, CatalogSettings deployment)
    {
        var services = builder.Services;
        BrowserSecurity.AddAttemptLimits(services);
        services.AddSankravIdentity(builder.Configuration.GetSection("OperatorIdentity"),
            new IdentityWebRoutes(Pages, "/sign-in", "/sign-in"));
        services.AddOptions<IdentityClientOptions>().Validate(o => Matches(o, deployment), "Identity deployment mismatch.");
        services.AddOptions<IdentityClientOptions>().Validate(o =>
            deployment.Sender.Mode != WhatsAppMode.MetaLive && o.ReceiverOrigin == null
            || builder.Configuration.GetValue<int>("OperatorIdentity:ReceiverPort") is > 0 and <= 65535,
            "A dedicated private receiver listener is required.");
        services.AddScoped<IdentityOperatorStore>();
        services.AddScoped<OperatorAttemptStore>();
        services.AddScoped<IIdentityAttemptStore>(sp => sp.GetRequiredService<OperatorAttemptStore>());
        services.AddScoped<OperatorFederation>();
        services.AddScoped<IIdentityCompletion>(sp => sp.GetRequiredService<OperatorFederation>());
        services.AddScoped<OperationProofs>();
        services.AddSingleton<IIdentityCredentialSource, AdminSecretSource>();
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
            WhatsAppMode.MetaLive => "messages",
            _ => ""
        };
        return product.Length > 0 && options.Product == product && options.ClientId.StartsWith(product + "-web-", StringComparison.Ordinal)
            && options.RequiredMethods.Contains("mfa", StringComparer.Ordinal) && options.LogoutReturnPath == "/auth/logout-callback"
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

    public async Task<IResult> CompleteAsync(HttpContext context, IdentityResult verified, string returnPage, CancellationToken ct)
    {
        if (config.GetValue<bool>("OperatorIdentity:AdmissionPaused"))
        {
            return Results.Json(new { error = "Access is paused.", accessUnavailable = true }, statusCode: 503);
        }
        var attempt = context.RequestServices.GetRequiredService<OperatorAttemptStore>().CompletedAttemptId;
        var joining = returnPage == "/join";
        var access = context.RequestServices.GetRequiredService<OperatorAccess>();
        if (joining && await access.HasActiveSessionAsync(context))
        {
            access.ForgetInvitation(context);
            return Results.Ok(new { outcome = "denied", returnPage });
        }
        if (attempt is null || verified.Iss != Issuer || verified.Aud != options.Value.ClientId || !verified.Amr.Contains("mfa"))
        {
            access.ForgetInvitation(context);
            return Results.Unauthorized();
        }
        var auth = new IdentityLogin(verified.Iss, options.Value.Product, verified.Aud, verified.Sub, verified.Sid,
            verified.SecurityRevision, DateTimeOffset.FromUnixTimeSeconds(verified.AuthTime), verified.Amr, attempt);
        var status = await CheckAsync(verified.Sub, verified.Sid, ct);
        var lifetime = TimeSpan.FromMinutes(Math.Clamp(config.GetValue("Admin:AbsoluteMinutes", 480), 1, 1440));
        var decision = joining
            ? await store.JoinAsync(auth, status, lifetime, token => RecheckAsync(auth, token), ct,
                context.RequestServices.GetRequiredService<IdentityWorkWakeup>().Notify)
            : await store.EstablishAsync(auth, status, clock.GetUtcNow(), lifetime, ct);
        if (decision.Outcome != "unavailable")
        {
            access.ForgetInvitation(context);
        }
        if (decision.Outcome == "approved" && decision.SessionId.HasValue)
        {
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
}
