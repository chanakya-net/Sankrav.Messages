using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Delivery;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.Publisher;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MessageBridge.Admin;

internal sealed partial class DeliveryApi
{
    internal sealed record Resend(Guid PreviewId, string Reason, bool Acknowledge);
    internal sealed record Resume(Guid IncidentId, string Reason, bool CanaryVerified);

    private static void RequireReason(string reason)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > 160 || reason.Any(char.IsControl) ||
            reason.Contains("://", StringComparison.Ordinal))
        {
            throw new CatalogError(400, "Provide a short reason without links or personal details.");
        }
    }

    private async Task<IResult> ResumeAsync(HttpContext c, Resume body)
    {
        RequireReason(body.Reason);
        if (!body.CanaryVerified)
        {
            return Results.BadRequest();
        }
        await using var tx = await catalog.LockAsync();
        var incident = await db.Set<SenderIncident>().SingleOrDefaultAsync(i => i.Id == body.IncidentId &&
            i.Scope == settings.Scope && i.Sender == settings.Sender.PhoneNumberId && i.Resumed == null);
        if (incident == null)
        {
            return Results.Conflict();
        }
        incident.Actor = c.User.Identity!.Name;
        incident.Resumed = DateTimeOffset.UtcNow;
        incident.Reason = body.Reason;
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return Results.Ok();
    }

    private async Task<object> LinksAsync(WhatsAppDispatch dispatch, string actor) =>
        await (from link in db.Set<DeliveryLink>()
               join parent in db.Set<WhatsAppDispatch>() on link.ParentId equals parent.Id
               where link.Scope == settings.Scope && link.Actor == actor &&
                  (link.ParentId == dispatch.Id || link.Id.ToString() == dispatch.TransactionReference)
               select new { parent = parent.TransactionReference, child = link.Id, link.State }).ToListAsync();

    private async Task<IResult> ResendAsync(HttpContext c, Guid id, Resend body)
    {
        RequireReason(body.Reason);
        if (!body.Acknowledge || !config.GetValue<bool>("Delivery:Resend") || !TestMessages.Enabled(settings, config))
        {
            throw new CatalogError(400, "Resend unavailable or duplicate risk not acknowledged.");
        }
        await using var tx = await db.Database.BeginTransactionAsync();
        await DeliveryProjection.LockAsync(db, id);
        var parent = await FindAsync(c, id);
        var actor = c.User.Identity!.Name!;
        var existing = await db.Set<DeliveryLink>().SingleOrDefaultAsync(x => x.ParentId == id);
        if (existing != null)
        {
            return existing.Actor == actor && existing.PreviewId == body.PreviewId && existing.Reason == body.Reason
                ? Results.Ok(new { requestId = existing.Id }) : Results.Conflict();
        }
        var preview = await db.Set<DeliveryReview>().SingleOrDefaultAsync(x => x.Id == body.PreviewId &&
            x.DispatchId == id && x.Actor == actor && x.Action == "Preview" && x.Reason == "Resend eligible");
        var now = DateTimeOffset.UtcNow;
        if (preview == null || preview.At.AddMinutes(5) <= now ||
            !await RecoveryGate.EligibleAsync(db, settings, parent, preview.Revision, actor))
        {
            throw new CatalogError(409, "Preview expired or changed. Review the latest evidence.");
        }
        var link = new DeliveryLink
        {
            Id = Guid.NewGuid(),
            ParentId = id,
            PreviewId = preview.Id,
            Scope = settings.Scope,
            Actor = actor,
            Reason = body.Reason,
            Revision = preview.Revision,
            Acknowledged = now,
            Due = now
        };
        db.Add(link);
        db.Add(new AuditEntry
        {
            Id = link.Id,
            Scope = settings.Scope,
            Actor = actor,
            Action = TestMessages.Action,
            ApplicationId = TestMessages.Application,
            Version = 0,
            Reason = link.Id.ToString()
        });
        db.Add(new DeliveryReview
        {
            Id = Guid.NewGuid(),
            DispatchId = id,
            Actor = actor,
            Action = "Resend authorized with duplicate risk",
            Reason = body.Reason,
            Revision = preview.Revision,
            At = now
        });
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return Results.Accepted(value: new { requestId = link.Id });
    }
}

internal sealed class LinkedPublisher(IServiceScopeFactory scopes, CatalogSettings settings, ILogger<LinkedPublisher> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<MessageBridgeDbContext>();
                var publisher = scope.ServiceProvider.GetRequiredService<IMessageBridgePublisher>();
                await ProcessAsync(db, publisher);
            }
            catch (Exception e) when (e is NpgsqlException or TimeoutException or DbUpdateException
                or IOException or InvalidOperationException or System.Net.Sockets.SocketException or CatalogError)
            {
                log.LogWarning("Linked request processing interrupted. Check the original timeline.");
            }
        }
    }

    internal async Task ProcessAsync(MessageBridgeDbContext db, IMessageBridgePublisher publisher)
    {
        var now = DateTimeOffset.UtcNow;
        var pending = db.Set<DeliveryLink>().Where(x => x.Scope == settings.Scope && x.State == "Pending" && x.Due <= now);
        var link = await pending.OrderBy(x => x.Due).FirstOrDefaultAsync();
        if (link == null)
        {
            return;
        }
        link.State = "Unconfirmed";
        await db.SaveChangesAsync();
        // A broker timeout is ambiguous. Never start a second publish for the same confirmation.
        var parent = await db.Set<WhatsAppDispatch>().SingleAsync(x => x.Id == link.ParentId);
        var result = await RecoveryGate.EligibleAsync(db, settings, parent, link.Revision, link.Actor)
            ? await TestMessages.PublishAsync(publisher, link.Id, null, settings.Sender.AllowedTestRecipient)
            : "Blocked";
        link.State = result;
        await db.SaveChangesAsync();
    }
}
