using System.Security.Cryptography;
using System.Text.Json;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.Infrastructure.Reporting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Admin;

internal sealed record Selection(string? Application, string? Tenant, string? Correlation, string? Revision,
    string? Market, string? Status, DateOnly? From, DateOnly? To, bool? Events, int? Size, string? Order,
    string? Snapshot, string? Cursor);

internal sealed partial class ReportApi(MessageBridgeDbContext db, CatalogSettings settings, IDataProtectionProvider keys,
    [FromKeyedServices("reports")] MessageBridgeDbContext? reader = null, TimeProvider? clock = null)
{
    private sealed record Page(long Generation, DateTimeOffset AsOf, DateTimeOffset? Oldest, DateTimeOffset Expires,
        DateOnly From, DateOnly To, DateOnly? Day = null, DateTimeOffset? Submitted = null, Guid? Dispatch = null);

    internal static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/summaries/{area}", (ReportApi service, HttpContext c, string area, [AsParameters] SummaryQuery query) =>
            service.SummaryAsync(c, area, query));
        api.MapGet("/messages", (ReportApi service, HttpContext c, [AsParameters] Selection query) =>
            service.ReadAsync(c, query, "list"));
        api.MapGet("/usage", (ReportApi service, HttpContext c, [AsParameters] Selection query) =>
            service.ReadAsync(c, query, "usage"));
        api.MapGet("/messages/{id:guid}", (ReportApi service, HttpContext c, Guid id, [AsParameters] Selection query) =>
            service.ReadAsync(c, query, "detail", id));
        api.MapGet("/messages/export", (ReportApi service, HttpContext c, [AsParameters] Selection query) =>
            service.ReadAsync(c, query, "export"));
    }

    private static Selection Normalize(Selection query, DateTimeOffset now)
    {
        var local = now.ToOffset(TimeSpan.FromMinutes(330));
        var start = query.From ?? new DateOnly(local.Year, local.Month, 1);
        var end = query.To ?? (query.From == null ? start.AddMonths(1).AddDays(-1) : start);
        if (end < start || end.DayNumber - start.DayNumber >= 93 || query.Size is < 1 or > 200 ||
            query.Order is not (null or "asc" or "desc") ||
            new[] { query.Application, query.Tenant, query.Correlation, query.Revision, query.Market, query.Status }
                .Any(s => s?.Length > 128 || s?.Any(char.IsControl) == true))
        {
            throw new CatalogError(400, "Use at most 93 days, 200 rows and a valid sort order");
        }
        return query with
        {
            From = start,
            To = end,
            Size = query.Size ?? 50,
            Events = query.Events ?? false,
            Order = query.Order ?? "desc",
            Snapshot = null,
            Cursor = null
        };
    }

    private async Task<Page> ResolveAsync(IDataProtector protector, string? token, Selection q, DateTimeOffset now, CancellationToken ct)
    {
        if (token == null)
        {
            var mark = await (reader ?? db).Set<Checkpoint>().AsNoTracking().SingleOrDefaultAsync(r => r.Scope == settings.Scope, ct);
            return new Page(mark?.Generation ?? 0, mark?.AsOf ?? DateTimeOffset.MinValue, mark?.Oldest, now.AddMinutes(15),
                q.From!.Value, q.To!.Value);
        }
        try
        {
            var page = JsonSerializer.Deserialize<Page>(protector.Unprotect(token))!;
            if (page.Expires > now)
            {
                return page;
            }
        }
        catch (CryptographicException)
        {
            throw new CatalogError(400, "Invalid report cursor. Refresh your selection.");
        }
        throw new CatalogError(410, "Snapshot expired. Refresh your selection.");
    }

    private IQueryable<ReportRow> Filter(Selection q, Page page) =>
        (reader ?? db).Set<ReportRow>().AsNoTracking().Where(r => r.Scope == settings.Scope && r.Events == q.Events &&
            r.Generation <= page.Generation && (r.Until == null || r.Until > page.Generation) &&
            r.Day >= q.From && r.Day <= q.To && (q.Application == null || r.Application == q.Application) &&
            (q.Tenant == null || r.Tenant == q.Tenant) && (q.Revision == null || r.Revision == q.Revision) &&
            (q.Correlation == null || r.Correlation == q.Correlation) && (q.Market == null || r.Market == q.Market) &&
            (q.Status == null || r.Status == q.Status));

    internal async Task<IResult> ReadAsync(HttpContext c, Selection query, string action, Guid? id = null)
    {
        var ct = c.RequestAborted;
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var actor = c.User.Identity!.Name!;
        var (q, page, snapshot, cursors) = await BindAsync(query, actor, action, now, ct);
        var data = Filter(q, page);
        if (id != null)
        {
            var row = await data.FirstOrDefaultAsync(r => r.Dispatch == id, ct) ?? throw new CatalogError(404, "Not found");
            return Results.Ok(JsonSerializer.Deserialize<JsonElement>(row.Detail));
        }
        var metadata = new
        {
            page.Generation,
            page.AsOf,
            page.Oldest,
            Zone = "Asia/Kolkata",
            Filters = q,
            Snapshot = snapshot,
            Stale = page.AsOf < now.AddMinutes(-1) || page.Oldest < now.AddMinutes(-1)
        };
        if (action == "usage")
        {
            return Results.Ok(new { Metadata = metadata, Rows = await UsageAsync(data, ct) });
        }
        var ascending = q.Order == "asc";
        if (page.Day is DateOnly day && page.Submitted is DateTimeOffset submitted && page.Dispatch is Guid dispatch)
        {
            data = ascending
                ? data.Where(x => x.Submitted > submitted || x.Submitted == submitted &&
                    (x.Dispatch.CompareTo(dispatch) > 0 || x.Dispatch == dispatch && x.Day > day))
                : data.Where(x => x.Submitted < submitted || x.Submitted == submitted &&
                    (x.Dispatch.CompareTo(dispatch) < 0 || x.Dispatch == dispatch && x.Day < day));
        }
        var ordered = ascending ? data.OrderBy(x => x.Submitted).ThenBy(x => x.Dispatch).ThenBy(x => x.Day)
            : data.OrderByDescending(x => x.Submitted).ThenByDescending(x => x.Dispatch).ThenByDescending(x => x.Day);
        var limit = action == "export" ? 10000 : q.Size!.Value;
        var rows = await ordered.Take(limit + 1).Select(r => new
        {
            r.Day,
            r.Dispatch,
            r.Application,
            r.Tenant,
            r.Correlation,
            r.Revision,
            r.Market,
            r.Processing,
            r.Status,
            r.Reason,
            r.Conflict,
            r.Submitted,
            r.Requested,
            r.Accepted,
            r.Sent,
            r.Delivered,
            r.Read,
            r.Failed,
            r.Blocked,
            r.Suppressed,
            r.Unknown,
            r.Pending,
            r.Retries,
            r.Estimate,
            r.Unpriced,
            r.Held,
            r.Settled
        }).ToListAsync(ct);
        if (action == "export")
        {
            return await ExportAsync(rows, q, actor, page, ct);
        }
        var next = rows.Count <= limit ? null : cursors.Protect(JsonSerializer.Serialize(page with
        {
            Submitted = rows[limit - 1].Submitted,
            Day = rows[limit - 1].Day,
            Dispatch = rows[limit - 1].Dispatch
        }));
        return Results.Ok(new { Metadata = metadata, Rows = rows.Take(limit), Next = next });
    }

    private async Task<(Selection, Page, string, IDataProtector)> BindAsync(Selection query, string actor, string action,
        DateTimeOffset now, CancellationToken ct)
    {
        if (query.Cursor != null && (query.Snapshot != null || action != "list"))
        {
            throw new CatalogError(400, "Use a cursor only for paging message history.");
        }
        var predicates = query with
        {
            From = null,
            To = null,
            Size = null,
            Order = null,
            Events = query.Events ?? false,
            Cursor = null,
            Snapshot = null
        };
        var root = keys.CreateProtector("reports.v2", settings.Scope, actor, JsonSerializer.Serialize(predicates));
        var snapshots = root.CreateProtector("snapshot");
        var cursors = root.CreateProtector("cursor", query.Order ?? "desc");
        var token = query.Cursor ?? query.Snapshot;
        var q = token == null ? Normalize(query, now) : query;
        var page = await ResolveAsync(query.Cursor == null ? snapshots : cursors, token, q, now, ct);
        if (token != null)
        {
            q = Normalize(query with { From = query.From ?? page.From, To = query.To ?? page.To }, now);
            if (q.From != page.From || q.To != page.To)
            {
                throw new CatalogError(400, "Report dates changed. Refresh your selection.");
            }
        }
        var snapshot = snapshots.Protect(JsonSerializer.Serialize(page with { Day = null, Submitted = null, Dispatch = null }));
        return (q, page, snapshot, cursors);
    }
}
