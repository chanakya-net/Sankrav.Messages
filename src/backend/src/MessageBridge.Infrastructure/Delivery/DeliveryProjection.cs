using System.Text.Json;
using MessageBridge.Contracts.V1;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Infrastructure.Delivery;

public static class DeliveryProjection
{
    public static (string State, bool Conflict, string? Reason) Reduce(string state, IReadOnlyList<DeliveryItem> facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        var delivered = facts.Any(x => x.Kind is "delivered" or "read");
        var failed = facts.Where(x => x.Kind == "failed").OrderByDescending(x => x.ProviderTime)
            .ThenBy(x => x.Id, StringComparer.Ordinal).FirstOrDefault();
        var conflict = facts.Select(x => x.ProviderId).Distinct().Skip(1).Any() || (delivered && failed != null);
        var result = state switch
        {
            _ when facts.Any(x => x.Kind == "read") => "Read",
            _ when delivered => "Delivered",
            _ when failed != null => "Failed",
            _ when facts.Any(x => x.Kind == "sent") => "Sent",
            "Held" => "Unknown",
            "Preparing" or "RetryScheduled" => "Pending",
            "Parked" => "Failed",
            "Blocked" => "Suppressed",
            _ => state
        };
        var code = failed?.Code?.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return (result, conflict, conflict ? "ConflictingEvidence" : code);
    }

    public static async Task<int> RunAsync(MessageBridgeDbContext db, CatalogSettings settings, DateTimeOffset now,
        CancellationToken ct, bool dryRun = false)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(settings);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var scope = settings.Scope;
        var inbox = db.Set<DeliveryItem>();
        var pending = db.Database.IsRelational()
            ? await inbox.FromSql($"""
                SELECT * FROM (SELECT * FROM delivery_inbox WHERE "Scope" = {scope} AND "Match" = 'Waiting'
                    AND "Due" <= {now} ORDER BY "Due", "Id" LIMIT 100 FOR UPDATE SKIP LOCKED) work
                WHERE pg_try_advisory_xact_lock(hashtextextended("ProviderId", 3))
                """).ToListAsync(ct)
            : await inbox.Where(x => x.Scope == scope && x.Match == "Waiting" && x.Due <= now)
                .OrderBy(x => x.Due).Take(100).ToListAsync(ct);
        var batch = new ProjectionBatch(db, settings, now, ct);
        var count = await batch.ApplyAsync(pending);
        await db.SaveChangesAsync(ct);
        if (dryRun)
        {
            await tx.RollbackAsync(ct);
            db.ChangeTracker.Clear();
        }
        else
        {
            await tx.CommitAsync(ct);
        }
        return pending.Count + count;
    }

    public static async Task<(int Checked, int Changes)> RebuildAsync(MessageBridgeDbContext db, CatalogSettings settings,
        bool dryRun, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(settings);
        if (db.ChangeTracker.HasChanges())
        {
            throw new InvalidOperationException("Rebuild requires a clean context.");
        }
        var total = 0;
        var changes = 0;
        Guid? after = null;
        while (true)
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var query = db.Set<WhatsAppDispatch>().Where(d => d.Scope == settings.Scope);
            if (after.HasValue)
            {
                query = query.Where(d => d.Id.CompareTo(after.Value) > 0);
            }
            var ids = await query.OrderBy(d => d.Id).Select(d => d.Id).Take(100).ToArrayAsync(ct);
            if (ids.Length == 0)
            {
                return (total, changes);
            }
            var batch = new ProjectionBatch(db, settings, DateTimeOffset.UtcNow, ct);
            await batch.ApplyAsync([], ids);
            var views = db.ChangeTracker.Entries<DeliveryView>().Where(e => ids.Contains(e.Entity.DispatchId)).ToArray();
            if (views.Length != ids.Length)
            {
                throw new InvalidOperationException("Dispatch busy. Stop projection and retry the rebuild.");
            }
            total += ids.Length;
            changes += views.Count(e => e.State == EntityState.Added || e.Property(x => x.Version).IsModified);
            if (dryRun)
            {
                await tx.RollbackAsync(ct);
            }
            else
            {
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
            }
            after = ids[^1];
        }
    }

    public static async Task LockAsync(MessageBridgeDbContext db, Guid id, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (db.Database.IsRelational())
        {
            await db.Database.ExecuteSqlAsync($"SELECT 1 FROM whatsapp_dispatch WHERE \"Id\" = {id} FOR UPDATE", token);
        }
    }

    public static string Fallback(WhatsAppDispatch dispatch)
    {
        ArgumentNullException.ThrowIfNull(dispatch);
        if (dispatch.Legacy && dispatch.State == "Held")
        {
            return "Unverified";
        }
        return dispatch.Reason == "RequestExpired" ? "Expired" : Reduce(dispatch.State, []).State;
    }

    internal sealed record Evidence(WhatsAppDispatch Dispatch, MessageProcessingRecord Record,
        List<DeliveryItem> Facts, List<WhatsAppAttempt> Attempts, bool LinkedConflict);

    internal static (string State, bool Conflict, string? Reason) Evaluate(Evidence evidence)
    {
        var d = evidence.Dispatch;
        var facts = evidence.Facts;
        var result = Reduce(d.State, facts);
        if (facts.Count == 0)
        {
            result.State = Fallback(d);
            result.Reason = d.Reason ?? evidence.Attempts.OrderByDescending(a => a.Number).FirstOrDefault()?.ErrorCode;
        }
        var receipts = evidence.Attempts.Where(a => a.ProviderId != null).ToArray();
        if (receipts.Any(a => facts.Any(i => i.Attempt == a.Number && i.ProviderId != a.ProviderId)))
        {
            result = ("Unknown", true, "ProviderIdentityMismatch");
        }
        else if (receipts.Select(a => a.ProviderId).Distinct().Skip(1).Any() || evidence.LinkedConflict)
        {
            result.Conflict = true;
            result.Reason = evidence.LinkedConflict ? "LinkedSubmissionConflict" : "MultipleProviderReceipts";
        }
        return result;
    }

    internal static void Project(MessageBridgeDbContext db, Evidence evidence, DeliveryView? view,
        CatalogSettings settings, DateTimeOffset now)
    {
        var d = evidence.Dispatch;
        var id = d.Id;
        d.ProjectionDue = false;
        if (view == null)
        {
            view = new DeliveryView { DispatchId = id, State = "" };
            db.Add(view);
        }
        var result = Evaluate(evidence);
        view.SourceVersion = d.Version;
        view.Revision++;
        if (view.State == result.State && view.Conflict == result.Conflict && view.Reason == result.Reason &&
            view.NextEligibleAt == d.NextEligibleAt)
        {
            return;
        }
        view.NextEligibleAt = d.NextEligibleAt;
        view.Version++;
        view.Updated = now;
        (view.State, view.Conflict, view.Reason) = result;
        if (d.Legacy || d.CredentialVersion != null)
        {
            return;
        }
        var record = evidence.Record;
        var status = new WhatsAppDeliveryStatusV1
        {
            ApplicationId = d.ApplicationId,
            TenantId = d.TenantId,
            MessageId = record.MessageId,
            DispatchId = d.Id,
            NextEligibleAt = d.NextEligibleAt,
            MessageType = record.MessageType,
            CorrelationId = record.CorrelationId,
            Environment = settings.Environment,
            EventId = Guid.NewGuid(),
            ProjectionVersion = view.Version,
            State = view.State,
            Conflict = view.Conflict,
            Reason = view.Reason,
            OccurredAtUtc = now
        };
        db.Add(new DeliveryEvent
        {
            Id = status.EventId,
            DispatchId = id,
            Version = view.Version,
            Application = d.ApplicationId,
            Scope = settings.Scope,
            Payload = JsonSerializer.Serialize(status),
            Created = now,
            Due = now
        });
    }
}
