using MassTransit;
using MessageBridge.Infrastructure.Delivery;
using MessageBridge.Contracts.V2;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.Infrastructure.Providers;
using MessageBridge.Publisher;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Admin;

internal sealed record TestRequest(Guid RequestId, string Template, Guid? Revision, int Version, bool Confirmed,
    string ApplicationId = "metatest");
internal sealed record TestResult(Guid RequestId, string State, Guid? DispatchId = null);

internal static class TestMessages
{
    internal const string Application = "metatest";
    internal const string Tenant = "test-shop";
    internal const string Action = "Test send requested";

    internal static bool Enabled(CatalogSettings settings, IConfiguration config) =>
        settings.Sender.Mode == WhatsAppMode.MetaTest && settings.Environment == Application &&
        config.GetValue<bool>("Admin:TestMessages") && settings.Sender.AllowedTestRecipient.Length >= 8;

    internal static void Register(WebApplicationBuilder builder, CatalogSettings settings)
    {
        var config = builder.Configuration;
        if (!config.GetValue<bool>("Admin:TestMessages"))
        {
            return;
        }
        if (!Enabled(settings, config) || !settings.Bindings.TryGetValue(Application, out var binding) ||
            config["MessageBridge:Topology:EnvironmentPrefix"] != Application ||
            Environment.GetEnvironmentVariable(binding.KeyVariable) is not { Length: 44 } key ||
            Convert.FromBase64String(key).Length != 32)
        {
            throw new InvalidOperationException("Configure the dedicated MetaTest sender, recipient and route.");
        }
        if (config["Admin:TestLinkPrefix"] is { Length: > 0 } prefix)
        {
            binding.Prefixes = [prefix];
        }
        builder.Services.AddMassTransit(bus => bus.UsingRabbitMq((_, cfg) =>
            cfg.Host(config["RabbitMq:Host"]!, 5672, "/", host =>
            {
                host.Username(config["RabbitMq:Username"]!);
                host.Password(config["RabbitMq:Password"]!);
                host.PublisherConfirmation = true;
            })));
        builder.Services.AddMessageBridgePublisher(o =>
        {
            o.EnvironmentPrefix = Application;
            o.UtilityApplication = Application;
            o.UtilityKeyVariable = binding.KeyVariable;
            o.DefaultTenantId = Tenant;
            o.AllowedTenantIds = [Tenant];
        });
    }

    internal static void Map(RouteGroupBuilder api)
    {
        api.MapPost("/test-messages", SendAsync);
        api.MapGet("/test-messages/{id:guid}", StatusAsync);
    }

    private static async Task<IResult> SendAsync(TestRequest request, HttpContext context, CatalogSettings settings,
        TemplateCatalog catalog, MessageBridgeDbContext db, IConfiguration config)
    {
        if (!Enabled(settings, config))
        {
            return Results.NotFound();
        }
        if (request.RequestId == Guid.Empty || !request.Confirmed || !UtilityWire.ValidApp(request.ApplicationId) ||
            request.ApplicationId != Application && request.Template == "hello_world" ||
            !(request is { Template: "hello_world", Revision: null, Version: 0 } or
            { Template: "utility" or "authentication" or "marketing", Revision: not null, Version: > 0 }))
        {
            throw new CatalogError(400, "Confirm a test template and request ID.");
        }
        var actor = context.User.Identity!.Name!;
        SendUtilityCommand? command;
        await using (var tx = await catalog.LockAsync())
        {
            var previous = await catalog.History.SingleOrDefaultAsync(a => a.Id == request.RequestId);
            if (previous != null)
            {
                if (previous.Actor != actor || previous.Action != Action || previous.ApplicationId != request.ApplicationId ||
                    previous.RevisionId != request.Revision ||
                    previous.Version != request.Version)
                {
                    throw new CatalogError(409, "This test request ID is already in use.");
                }
                return Results.Ok(await ResultAsync(db, request.RequestId, settings.Scope));
            }
            command = request.Revision is Guid revision
                ? await TestTemplate.CreateAsync(request, await catalog.FindAsync(revision), catalog, settings, config)
                : null;
            db.Add(new AuditEntry
            {
                Id = request.RequestId,
                Actor = actor,
                Action = Action,
                Scope = settings.Scope,
                ApplicationId = request.ApplicationId,
                RevisionId = request.Revision,
                Version = request.Version,
                Reason = request.RequestId.ToString()
            });
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }
        // Commit the operator's intent first. An ambiguous broker result must never trigger another publish.
        var publisher = context.RequestServices.GetRequiredService<IMessageBridgePublisher>();
        var state = request.ApplicationId == Application
            ? await PublishAsync(publisher, request.RequestId, command, settings.Sender.AllowedTestRecipient)
            : await PublishManagedAsync(context.RequestServices.GetRequiredService<IBus>(), command!, catalog, settings);
        return Results.Accepted(value: new TestResult(request.RequestId, state));
    }

    private static async Task<string> PublishManagedAsync(IBus bus, SendUtilityCommand command,
        TemplateCatalog catalog, CatalogSettings settings)
    {
        var app = command.ApplicationId;
        var key = await catalog.Credentials.AsNoTracking().SingleOrDefaultAsync(k =>
            k.ApplicationId == app && !k.Revoked && k.Until == null && k.Ready != null);
        if (key == null || settings.ActiveSecret(app, key.Version) is not string secret)
        {
            return "Blocked";
        }
        var route = UtilityWire.Route(app);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var endpoint = await bus.GetSendEndpoint(new Uri($"exchange:{settings.Environment}-{route}"));
            await endpoint.Send(UtilityWire.Seal(command, settings.Environment + ":" + route, secret), context =>
            {
                context.GetPayload<RabbitMqSendContext>().Mandatory = true;
                context.SetRoutingKey(route);
            }, timeout.Token);
            return "Queued";
        }
        catch (Exception error) when (error is MassTransitException or TimeoutException or OperationCanceledException or IOException)
        {
            return "Unconfirmed";
        }
    }

    internal static async Task<string> PublishAsync(IMessageBridgePublisher publisher, Guid id, SendUtilityCommand? command, string phone)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var result = command != null
                ? await publisher.PublishUtilityAsync(command, timeout.Token)
                : await publisher.PublishWhatsAppMessageAsync(new()
                {
                    MessageId = id.ToString(),
                    CorrelationId = id.ToString(),
                    TenantId = Tenant,
                    PhoneNumber = phone,
                    TemplateId = "hello_world",
                    LanguageCode = "en-US"
                }, timeout.Token);
            return result.IsError ? "Blocked" : "Queued";
        }
        catch (Exception error) when (error is MassTransitException or TimeoutException or OperationCanceledException or IOException)
        {
            return "Unconfirmed";
        }
    }

    private static async Task<IResult> StatusAsync(Guid id, HttpContext context, CatalogSettings settings,
        TemplateCatalog catalog, MessageBridgeDbContext db, IConfiguration config)
    {
        var actor = context.User.Identity!.Name!;
        if (!Enabled(settings, config) || !await catalog.History.AnyAsync(a => a.Id == id && a.Actor == actor && a.Action == Action))
        {
            return Results.NotFound();
        }
        return Results.Ok(await ResultAsync(db, id, settings.Scope));
    }

    private static async Task<TestResult> ResultAsync(MessageBridgeDbContext db, Guid id, string scope)
    {
        var app = await db.Set<AuditEntry>().Where(a => a.Scope == scope && a.Id == id)
            .Select(a => a.ApplicationId).SingleOrDefaultAsync();
        var reference = id.ToString();
        var dispatch = await db.Set<WhatsAppDispatch>().Where(d => d.TransactionReference == reference &&
            (app == null || app == Application ? d.TenantId == Tenant : d.ApplicationId == app && d.TenantId == "") &&
            d.Policy == "MetaTest" && (d.Scope == null || d.Scope == scope))
            .FirstOrDefaultAsync();
        if (dispatch == null)
        {
            return new TestResult(id, "Unconfirmed");
        }
        var view = await db.Set<DeliveryView>().FindAsync(dispatch.Id);
        return new TestResult(id, view?.State ?? DeliveryProjection.Fallback(dispatch), dispatch.Scope == null ? null : dispatch.Id);
    }
}
