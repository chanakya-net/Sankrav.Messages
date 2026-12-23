using System.Security.Cryptography.X509Certificates;
using MessageBridge.Infrastructure.Catalog;
using Microsoft.Extensions.Options;
using Sankrav.Identity.AspNetCore;
using Sankrav.Identity.Client;

namespace MessageBridge.Admin;

// These deployment values also partition sessions, invitations and the durable inbox.
// Publisher can rotate credentials, but cannot silently move this installation to another client.
internal sealed record OperatorProfile(string Issuer, string Product, string ClientId, int StatusFreshnessSeconds)
{
    internal static OperatorProfile From(IdentityClientOptions options) =>
        new(options.Issuer, options.Product, options.ClientId, options.StatusFreshnessSeconds);
}

internal static class PublisherIdentity
{
    internal static void Register(WebApplicationBuilder builder, CatalogSettings deployment, IdentityWebRoutes routes)
    {
        var section = builder.Configuration.GetSection("OperatorIdentity");
        var services = builder.Services;
        var mode = section["Mode"] ?? "Files";
        if (section.GetValue<DateTimeOffset?>("ActivationUntil") is { } until
            && (mode != "Publisher" || until.Offset != TimeSpan.Zero || until > DateTimeOffset.UtcNow.AddMinutes(30)))
        {
            throw new InvalidOperationException("Activation requires Publisher and a UTC deadline within 30 minutes.");
        }
        switch (mode)
        {
            case "Files":
                services.AddSankravIdentity(section, routes);
                services.AddOptions<IdentityClientOptions>().Validate(o => OperatorFederation.Matches(o, deployment),
                    "Identity deployment mismatch.");
                services.AddOptions<IdentityClientOptions>().Validate(o => o.ReceiverOrigin == null
                    || section.GetValue<int>("ReceiverPort") is > 0 and <= 65535, "A dedicated private receiver listener is required.");
                services.AddSingleton<IIdentityCredentialSource, AdminSecretSource>();
                services.AddSingleton(sp => OperatorProfile.From(sp.GetRequiredService<IOptions<IdentityClientOptions>>().Value));
                break;
            case "Publisher":
                RegisterRuntime(builder, section, deployment, routes);
                break;
            default:
                throw new InvalidOperationException("Unknown OperatorIdentity mode.");
        }
    }

    private static void RegisterRuntime(WebApplicationBuilder builder, IConfigurationSection section,
        CatalogSettings deployment, IdentityWebRoutes routes)
    {
        var expected = new IdentityClientOptions
        {
            Issuer = Required(section, "Issuer"),
            Product = Required(section, "Product"),
            ClientId = Required(section, "ClientId"),
            PublicOrigin = Required(section, "PublicOrigin"),
            ReceiverOrigin = Required(section, "ReceiverOrigin"),
            LogoutReturnPath = "/auth/logout-callback"
        };
        if (!OperatorFederation.Matches(expected, deployment) || section.GetValue<int>("ReceiverPort") is <= 0 or > 65535
            || string.Equals(expected.PublicOrigin, expected.ReceiverOrigin, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(builder.Configuration["Admin:KeyDirectory"])
            || section.GetSection("CredentialReferences").Exists() || section["SecretDirectory"] != null
            || section["LogoutReturnPath"] is not (null or "/auth/logout-callback")
            || section["CallbackPath"] is not (null or "/auth/identity/callback")
            || section.GetSection("RequiredMethods").Exists() || !section.GetValue<bool>("ReportApplication"))
        {
            throw new InvalidOperationException("Invalid Publisher deployment, key storage or receipt settings.");
        }
        var trust = new IdentityBindingTrust(expected.Issuer, Required(section, "Publisher"),
            Required(section, "Workload"), [expected.PublicOrigin], expected.ReceiverOrigin)
        {
            AllowEventConfirmation = true,
            AllowInvitations = true,
            LogoutReturnPath = expected.LogoutReturnPath
        };
        var services = builder.Services;
        // The host owns the certificate through the singleton factory, including CLI hosts.
#pragma warning disable CA2000
        var certificate = X509Certificate2.CreateFromPemFile(Required(section, "ClientCertificate"),
            Required(section, "ClientPrivateKey"));
#pragma warning restore CA2000
        try
        {
            services.AddRuntimeSankravIdentity(trust, certificate, routes, _ => expected.ClientId);
            services.AddSingleton(_ => certificate);
        }
        catch
        {
            certificate.Dispose();
            throw;
        }
        services.AddSingleton(OperatorProfile.From(expected));
        services.AddSingleton<PublisherSignIns>();
        services.AddScoped<AssignedIdentity>();
        services.AddScoped<MessageBridge.Infrastructure.Identity.IIdentityAssignment>(sp => sp.GetRequiredService<AssignedIdentity>());
        services.AddScoped<IProductIdentityClient>(sp => sp.GetRequiredService<AssignedIdentity>());
        services.AddScoped<IInvitationClient>(sp => sp.GetRequiredService<AssignedIdentity>());
    }

    private static string Required(IConfiguration section, string name) =>
        section[name] is { Length: > 0 } value ? value : throw new InvalidOperationException($"Missing OperatorIdentity:{name}.");

    internal static void Map(WebApplication app)
    {
        if (app.Services.GetService<IdentityRuntime>() != null)
        {
            app.MapRuntimeSankravIdentity();
            app.MapMethods("/auth/logout-callback", ["HEAD"], () => Results.NoContent());
            app.MapMethods("/join", ["HEAD"], () => Results.NoContent());
            return;
        }
        app.MapSankravIdentityWeb();
        app.MapSankravIdentityReceivers();
    }

    internal static async Task GuardAsync(HttpContext context, RequestDelegate next)
    {
        var request = context.Request;
        var trust = context.RequestServices.GetRequiredService<IdentityBindingTrust>();
        var origin = "https://" + request.Host.Value;
        var receiver = request.Path.StartsWithSegments("/internal/identity");
        var expected = receiver ? trust.ReceiverOrigin : trust.PublicOrigins[0];
        if (!origin.Equals(expected, StringComparison.OrdinalIgnoreCase)
            || receiver && request.Path != trust.EventPath && request.Path != trust.BackchannelPath)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        if (!HttpMethods.IsHead(request.Method) && (receiver || request.Path.StartsWithSegments("/auth/identity")
            || request.Path.StartsWithSegments("/v1")))
        {
            var services = context.RequestServices;
            var assigned = services.GetRequiredService<AssignedIdentity>();
            var current = assigned.RequireCurrent();
            if (services.GetRequiredService<IdentityRuntimeConnection>() != current)
            {
                throw new IdentityClientException("unavailable");
            }
            var options = services.GetRequiredService<IOptions<IdentityClientOptions>>().Value;
            if (!OperatorFederation.Matches(options, services.GetRequiredService<CatalogSettings>()))
            {
                throw new IdentityClientException("invalid_client");
            }
        }
        await next(context);
    }

    internal static bool CanInvite(IServiceProvider services)
    {
        if (services.GetService<AssignedIdentity>() == null)
        {
            return !string.IsNullOrWhiteSpace(services.GetRequiredService<IConfiguration>()
                ["OperatorIdentity:CredentialReferences:Invitations"]);
        }
        return !string.IsNullOrEmpty(services.GetRequiredService<IOptions<IdentityClientOptions>>()
            .Value.CredentialReferences.Invitations);
    }
}
