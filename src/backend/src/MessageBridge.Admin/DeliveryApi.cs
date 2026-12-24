using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Delivery;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Admin;

internal sealed partial class DeliveryApi(MessageBridgeDbContext db, TemplateCatalog catalog,
    CatalogSettings settings, IConfiguration config)
{
    internal sealed record Confirmation(Guid PreviewId, string Reason);
    internal static void Map(RouteGroupBuilder api)
    {
        api.MapPost("/deliveries/{id:guid}/resend", (DeliveryApi service, HttpContext c, Guid id, Resend body) =>
            service.ResendAsync(c, id, body));
        api.MapPost("/deliveries/resume", (DeliveryApi service, HttpContext c, Resume body) => service.ResumeAsync(c, body));
        api.MapGet("/deliveries", (DeliveryApi service, HttpContext c) => service.ListAsync(c));
        api.MapGet("/deliveries/{id:guid}", (DeliveryApi service, HttpContext c, Guid id) => service.DetailAsync(c, id));
        api.MapPost("/deliveries/{id:guid}/preview", (DeliveryApi service, HttpContext c, Guid id) => service.PreviewAsync(c, id));
        api.MapPost("/deliveries/{id:guid}/repair", (DeliveryApi service, HttpContext c, Guid id, Confirmation body) =>
            service.ReviewAsync(c, id, body, true));
        api.MapPost("/deliveries/{id:guid}/review", (DeliveryApi service, HttpContext c, Guid id, Confirmation body) =>
            service.ReviewAsync(c, id, body));
    }

    private IQueryable<WhatsAppDispatch> Visible(HttpContext context)
    {
        var actor = context.User.Identity!.Name!;
        var scoped = db.Set<WhatsAppDispatch>().Where(d => d.Scope == settings.Scope);
        if (settings.Sender.Mode == Infrastructure.Providers.WhatsAppMode.MetaLive)
        {
            return scoped.Where(d => d.Policy == "MetaLive" && d.Governed && !d.Legacy);
        }
        if (settings.Sender.Mode == Infrastructure.Providers.WhatsAppMode.MetaDev)
        {
            return scoped.Where(d => d.Policy == "MetaDev" && d.Governed && !d.Legacy && d.CredentialVersion != null);
        }
        if (settings.Simulation)
        {
            return scoped.Where(d => d.Policy == "Simulated");
        }
        if (!TestMessages.Enabled(settings, config))
        {
            return scoped.Where(d => d.Governed && !d.Legacy && d.Policy == "MetaTest");
        }
        return scoped.Where(d => d.Policy == "MetaTest" && (d.TenantId == TestMessages.Tenant ||
            d.CredentialVersion != null && d.TenantId == "") &&
            catalog.History.Any(a => a.Id.ToString() == d.TransactionReference && a.Actor == actor &&
                a.Action == TestMessages.Action && (d.CredentialVersion == null || a.ApplicationId == d.ApplicationId)));
    }

    private sealed class Row
    {
        public Guid Id { get; init; }
        public required string ApplicationId { get; init; }
        public required string TenantId { get; init; }
        public required string TemplateRevision { get; init; }
        public required string MessageId { get; init; }
        public required string Processing { get; init; }
        public required string State { get; init; }
        public string? Reason { get; init; }
        public DateTimeOffset CreatedAt { get; init; }
        public bool Conflict { get; init; }
        public int Attempts { get; init; }
    }

    internal sealed class DispatchState
    {
        public required WhatsAppDispatch Dispatch { get; init; }
        public required string Fallback { get; init; }
    }

    // Keep the fallback in the SQL expression for both operator and product status queries.
    internal static IQueryable<DispatchState> WithFallback(IQueryable<WhatsAppDispatch> dispatches) =>
        dispatches.Select(d => new DispatchState
        {
            Dispatch = d,
            Fallback = d.Legacy && d.State == "Held" ? "Unverified" :
                d.Reason == "RequestExpired" ? "Expired" : d.State == "Held" ? "Unknown" :
                d.State == "Preparing" || d.State == "RetryScheduled" ? "Pending" :
                d.State == "Parked" ? "Failed" : d.State == "Blocked" ? "Suppressed" : d.State
        });

    private IQueryable<Row> Rows(HttpContext c)
    {
        return from entry in WithFallback(Visible(c))
               let d = entry.Dispatch
               join p in db.MessageProcessingRecords on d.ProcessingId equals p.Id
               join v in db.Set<DeliveryView>() on d.Id equals v.DispatchId into groupView
               from v in groupView.DefaultIfEmpty()
               select new Row
               {
                   Id = d.Id,
                   ApplicationId = d.ApplicationId,
                   TenantId = d.TenantId,
                   TemplateRevision = d.TemplateRevision,
                   MessageId = p.MessageId,
                   CreatedAt = p.CreatedAt,
                   Processing = p.Status.ToString(),
                   State = v != null ? v.State : entry.Fallback,
                   Reason = v != null ? v.Reason : d.Reason,
                   Conflict = v != null && v.Conflict,
                   Attempts = db.Set<WhatsAppAttempt>().Count(a => a.DispatchId == d.Id)
               };
    }

    private static IQueryable<Row> Filter(IQueryable<Row> query, IQueryCollection q)
    {
        var app = q["application"].ToString();
        var merchant = q["merchant"].ToString();
        var template = q["template"].ToString();
        var state = q["state"].ToString();
        var request = q["request"].ToString();
        return query.Where(x => (app == "" || x.ApplicationId == app) && (merchant == "" || x.TenantId == merchant) &&
            (template == "" || x.TemplateRevision == template) && (request == "" || x.MessageId == request) &&
            (state == "" || x.State == state));
    }

    private async Task<IResult> ListAsync(HttpContext c)
    {
        var q = c.Request.Query;
        if (q.Any(pair => pair.Value.Count != 1 || pair.Value.ToString().Length > 256))
        {
            return Results.BadRequest();
        }
        var query = Filter(Rows(c), q);
        if (q["conflict"] == "true")
        {
            query = query.Where(x => x.Conflict);
        }
        var exceptions = q["exceptions"] == "true";
        if (exceptions)
        {
            string[] states = ["Unknown", "Unverified", "Failed", "Rejected", "Blocked", "Suppressed", "Expired"];
            query = query.Where(x => x.Conflict || states.Contains(x.State));
        }
        if (DateOnly.TryParseExact(q["date"], "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var date) && date < DateOnly.MaxValue)
        {
            var from = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            query = query.Where(x => x.CreatedAt >= from && x.CreatedAt < from.AddDays(1));
        }
        if (q.TryGetValue("cursor", out var cursor))
        {
            var key = cursor.ToString().Split('.');
            if (key.Length != 2 || !long.TryParse(key[0], out var ticks) || ticks < 0 || ticks > DateTime.MaxValue.Ticks ||
                !Guid.TryParse(key[1], out var last))
            {
                return Results.BadRequest();
            }
            var at = new DateTimeOffset(ticks, TimeSpan.Zero);
            query = query.Where(x => x.CreatedAt < at || (x.CreatedAt == at && x.Id.CompareTo(last) > 0));
        }
        var rows = await query.OrderByDescending(x => x.CreatedAt).ThenBy(x => x.Id).Take(26).ToListAsync();
        var issues = await db.Set<DeliveryItem>().Where(i => exceptions && i.Scope == settings.Scope &&
            (i.Match == "Quarantined" || (i.Match == "Waiting" && i.Alerted))).OrderBy(i => i.Received)
            .Select(i => new { i.Match, i.Received }).Take(25).ToListAsync();
        var incident = await IncidentAsync();
        var next = rows.Count > 25 ? $"{rows[24].CreatedAt.UtcTicks}.{rows[24].Id}" : null;
        var resumes = await db.Set<SenderIncident>().Where(i => exceptions && i.Scope == settings.Scope &&
            i.Sender == settings.Sender.PhoneNumberId && i.Resumed != null).OrderByDescending(i => i.Resumed)
            .Select(i => new { i.Actor, i.Resumed, i.Reason }).Take(25).ToListAsync();
        return Results.Ok(new { rows = rows.Take(25), more = next != null, next, issues, resumes, incident, asOf = DateTimeOffset.UtcNow });
    }

    private async Task<object?> IncidentAsync() =>
        await db.Set<SenderIncident>().Where(i => i.Scope == settings.Scope &&
            i.Sender == settings.Sender.PhoneNumberId && i.Resumed == null)
            .Select(i => new { i.Id, i.Code, i.Opened }).SingleOrDefaultAsync();

    private async Task<WhatsAppDispatch> FindAsync(HttpContext c, Guid id) =>
        await Visible(c).SingleOrDefaultAsync(x => x.Id == id) ?? throw new CatalogError(404, "Request unavailable.");

    private string? Mask(WhatsAppDispatch dispatch)
    {
        var sender = settings.Sender;
        if (!TestMessages.Enabled(settings, config) || string.IsNullOrEmpty(sender.DigestKeyEnvironmentVariable) ||
            Environment.GetEnvironmentVariable(sender.DigestKeyEnvironmentVariable) is not { Length: > 0 } key)
        {
            return null;
        }
        var bytes = System.Text.Encoding.UTF8.GetBytes(sender.AllowedTestRecipient);
        var hash = System.Security.Cryptography.HMACSHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key), bytes);
        return dispatch.DestinationDigest == "v1:" + Convert.ToHexString(hash) ? "••••" + sender.AllowedTestRecipient[^4..] : null;
    }

    private async Task<IResult> DetailAsync(HttpContext c, Guid id)
    {
        var d = await FindAsync(c, id);
        var p = await db.MessageProcessingRecords.SingleAsync(x => x.Id == d.ProcessingId);
        var v = await db.Set<DeliveryView>().FindAsync(id);
        var attempts = await db.Set<WhatsAppAttempt>().Where(x => x.DispatchId == id).OrderBy(x => x.Number)
            .Select(x => new { x.Number, x.StartedAt, x.Result, x.AcceptedAt, x.ErrorCode, x.ProviderCode, x.NextEligibleAt })
            .ToListAsync();
        var facts = await db.Set<DeliveryItem>().Where(x => x.DispatchId == id).OrderBy(x => x.ProviderTime).ThenBy(x => x.Received)
            .Select(x => new { x.Attempt, x.Kind, x.ProviderTime, x.Received, x.Code }).ToListAsync();
        var audit = await db.Set<DeliveryReview>().Where(a => a.DispatchId == id && a.Action != "Preview")
            .OrderByDescending(a => a.At)
            .Select(a => new { a.Actor, a.At, a.Action, a.Reason }).Take(100).ToListAsync();
        return Results.Ok(new
        {
            d.Id,
            d.ApplicationId,
            d.TenantId,
            d.TemplateRevision,
            d.Locale,
            d.Policy,
            settings.Environment,
            d.ExpiresAt,
            p.MessageId,
            p.CreatedAt,
            processing = p.Status.ToString(),
            state = v?.State ?? DeliveryProjection.Fallback(d),
            destination = Mask(d),
            conflict = v?.Conflict ?? false,
            reason = v?.Reason ?? d.Reason,
            links = await LinksAsync(d, c.User.Identity!.Name!),
            attempts,
            facts,
            audit,
            callbacks = config.GetValue<bool>("Delivery:Callbacks"),
            projected = v != null
        });
    }

    private async Task<IResult> PreviewAsync(HttpContext c, Guid id)
    {
        var d = await FindAsync(c, id);
        var v = await db.Set<DeliveryView>().FindAsync(id);
        if (v == null || v.SourceVersion != d.Version)
        {
            throw new CatalogError(409, "Delivery status is updating. Refresh the timeline.");
        }
        var decision = await DeliveryRepair.InspectAsync(db, settings, id);
        var resend = !decision.CanRepair && config.GetValue<bool>("Delivery:Resend") &&
            await RecoveryGate.EligibleAsync(db, settings, d, v.Revision, c.User.Identity!.Name!) &&
            !await db.Set<DeliveryLink>().AnyAsync(x => x.ParentId == id);
        var preview = new DeliveryReview
        {
            Id = Guid.NewGuid(),
            DispatchId = id,
            Actor = c.User.Identity!.Name!,
            Action = "Preview",
            At = DateTimeOffset.UtcNow,
            Reason = decision.CanRepair ? System.Text.Json.JsonSerializer.Serialize(decision) : resend ? "Resend eligible" : "Review only",
            Revision = v.Revision
        };
        db.Add(preview);
        await db.SaveChangesAsync();
        return Results.Ok(new
        {
            decision,
            previewId = preview.Id,
            expires = preview.At.AddMinutes(5),
            resend,
            blocker = resend ? "One linked greeting is eligible." : d.ExpiresAt <= preview.At ? "Request expired." :
                "No authorized resend input. Review only."
        });
    }

    private async Task<IResult> ReviewAsync(HttpContext c, Guid id, Confirmation body, bool repair = false)
    {
        if (string.IsNullOrWhiteSpace(body.Reason) || body.Reason.Length > 160 || body.Reason.Any(char.IsControl) ||
            body.Reason.Contains("://", StringComparison.Ordinal))
        {
            throw new CatalogError(400, "Provide a short reason without links or personal details.");
        }
        await using var tx = await db.Database.BeginTransactionAsync();
        await DeliveryProjection.LockAsync(db, id);
        var d = await FindAsync(c, id);
        var actor = c.User.Identity!.Name!;
        var preview = await db.Set<DeliveryReview>().SingleOrDefaultAsync(x =>
            x.Id == body.PreviewId && x.Actor == actor && x.DispatchId == id && x.Action == "Preview");
        var view = await db.Set<DeliveryView>().FindAsync(id);
        if (preview == null || view == null || preview.At.AddMinutes(5) <= DateTimeOffset.UtcNow ||
            preview.Revision != view.Revision || view.SourceVersion != d.Version)
        {
            throw new CatalogError(409, "Evidence changed or preview expired. Preview again.");
        }
        if (repair)
        {
            var decision = await DeliveryRepair.InspectAsync(db, settings, id);
            if (!decision.CanRepair || preview.Reason != System.Text.Json.JsonSerializer.Serialize(decision))
            {
                throw new CatalogError(409, "Repair unavailable. Preview again.");
            }
            await DeliveryRepair.ApplyAsync(db, settings, id, decision);
        }
        var action = repair ? "Status rebuilt from verified evidence" : "Reviewed";
        var existing = await db.Set<DeliveryReview>().SingleOrDefaultAsync(x => x.DispatchId == id &&
            x.Actor == actor && x.Revision == view.Revision && x.Action == action);
        if (existing != null)
        {
            return existing.Reason == body.Reason ? Results.Ok() : Results.Conflict();
        }
        db.Add(new DeliveryReview
        {
            Id = Guid.NewGuid(),
            DispatchId = id,
            Actor = actor,
            Action = action,
            Reason = body.Reason,
            At = DateTimeOffset.UtcNow,
            Revision = view.Revision
        });
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return Results.Ok();
    }
}
