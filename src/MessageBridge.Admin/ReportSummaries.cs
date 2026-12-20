using System.Security.Cryptography;
using System.Text.Json;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Reporting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Admin;

internal sealed record SummaryQuery(string? Application, DateOnly? From, DateOnly? To, string? Template,
    string? Status, int? Size, string? Cursor);

internal sealed partial class ReportApi
{
    private sealed record SummaryPage(Page Snapshot, int Offset, int Size)
    {
        internal int Limit => Size + 1;
    }

    private static readonly string[] DeliveryStates =
    [
        "Accepted", "Blocked", "Deferred", "Delivered", "Expired", "Failed", "Pending", "Queued", "Read", "Sent",
        "Submitting", "Suppressed", "Unknown"
    ];

    private static void ValidateSummary(string area, IQueryCollection fields, SummaryQuery query)
    {
        if (area is not ("applications" or "overview" or "usage" or "exceptions"))
        {
            throw new CatalogError(404, "Unknown summary");
        }
        if (fields.Any(f => f.Value.Count != 1 || string.IsNullOrWhiteSpace(f.Value[0]) || f.Key switch
        {
            "cursor" or "application" or "size" => false,
            "from" or "to" => area == "applications",
            "template" or "status" => area != "usage",
            _ => true
        }) || query.Size is < 1 or > 100 || query.Cursor?.Length > 2048 ||
            query.Application?.Length > 128 || query.Application?.Any(char.IsControl) == true ||
            query.Template?.Length > 64 || query.Template?.Any(char.IsControl) == true ||
            query.Status != null && !DeliveryStates.Contains(query.Status))
        {
            throw new CatalogError(400, "Invalid summary selection");
        }
    }

    internal async Task<IResult> SummaryAsync(HttpContext c, string area, SummaryQuery query)
    {
        ValidateSummary(area, c.Request.Query, query);
        var ct = c.RequestAborted;
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var actor = (OperatorSession)c.Items[typeof(OperatorSession)]!;
        var protector = keys.CreateProtector("summaries.v1", settings.Scope, actor.Id.ToString("D"), area,
            JsonSerializer.Serialize(query with { Cursor = null }));
        var selection = Normalize(new Selection(query.Application, null, null, null, null, query.Status,
            query.From, query.To, false, query.Size, null, null, null), now);
        var page = await SummaryPageAsync(area, selection, query.Cursor, protector, now, ct);
        var snapshot = page.Snapshot;
        var data = Filter(selection with { From = snapshot.From, To = snapshot.To }, snapshot);
        object[] items = area switch
        {
            "applications" => await ApplicationRowsAsync(selection.Application, page, ct),
            "overview" => await OverviewRowsAsync(data, page, ct),
            "usage" => await UsageRowsAsync(data, query.Template, page, ct),
            "exceptions" => await ExceptionRowsAsync(data, page, ct),
            _ => throw new CatalogError(404, "Unknown summary")
        };
        var next = items.Length <= page.Size ? null :
            protector.Protect(JsonSerializer.Serialize(page with { Offset = page.Offset + page.Size }));
        return Results.Ok(new
        {
            AsOf = area == "applications" ? now : snapshot.AsOf,
            Stale = area != "applications" && (snapshot.AsOf < now.AddMinutes(-1) || snapshot.Oldest < now.AddMinutes(-1)),
            Zone = "Asia/Kolkata",
            From = area == "applications" ? null : (DateOnly?)snapshot.From,
            To = area == "applications" ? null : (DateOnly?)snapshot.To,
            Rows = items.Take(page.Size),
            Next = next
        });
    }

    private async Task<SummaryPage> SummaryPageAsync(string area, Selection query, string? token,
        IDataProtector protector, DateTimeOffset now, CancellationToken ct)
    {
        if (token != null)
        {
            try
            {
                var saved = JsonSerializer.Deserialize<SummaryPage>(protector.Unprotect(token))!;
                return saved.Snapshot.Expires > now ? saved : throw new CatalogError(410, "Refresh this summary.");
            }
            catch (CryptographicException)
            {
                throw new CatalogError(400, "Invalid summary cursor. Refresh your selection.");
            }
        }
        var snapshot = area == "applications"
            ? new Page(0, now, null, now.AddMinutes(15), query.From!.Value, query.To!.Value)
            : await ResolveAsync(protector, null, query, now, ct);
        if (snapshot.AsOf == DateTimeOffset.MinValue)
        {
            throw new CatalogError(503, "Summary unavailable. Retry after the reporting service refreshes.");
        }
        return new SummaryPage(snapshot, 0, query.Size!.Value);
    }

    private async Task<object[]> ApplicationRowsAsync(string? application, SummaryPage page, CancellationToken ct)
    {
        var repo = new TemplateCatalog(db, settings);
        var published = from grant in repo.Grants
                        join revision in repo.Revisions on grant.Current equals revision.Id
                        where revision.Stop == null
                        select new { grant.ApplicationId, revision.Key, revision.Locale, revision.Variant, revision.Number };
        var rows = from app in repo.Registered
                   where application == null || app.ApplicationId == application
                   join version in published on app.ApplicationId equals version.ApplicationId into versions
                   from v in versions.DefaultIfEmpty()
                   orderby app.ApplicationId, v.Key, v.Locale, v.Variant
                   select new { Application = app.ApplicationId, app.Enabled, v.Key, v.Locale, v.Variant, Number = (int?)v.Number };
        return await rows.Skip(page.Offset).Take(page.Limit).ToArrayAsync(ct);
    }

    private static async Task<object[]> OverviewRowsAsync(IQueryable<ReportRow> data, SummaryPage page, CancellationToken ct) =>
        await data.GroupBy(x => x.Application)
            .Select(g => new
            {
                Application = g.Key,
                Requested = g.Sum(x => (long)x.Requested),
                Sent = g.Sum(x => (long)x.Sent),
                Delivered = g.Sum(x => (long)x.Delivered),
                Read = g.Sum(x => (long)x.Read),
                Failed = g.Sum(x => (long)x.Failed),
                Blocked = g.Sum(x => (long)x.Blocked)
            }).OrderBy(x => x.Application).Skip(page.Offset).Take(page.Limit).ToArrayAsync(ct);

    private static async Task<object[]> ExceptionRowsAsync(IQueryable<ReportRow> data, SummaryPage page, CancellationToken ct) =>
        await data.Where(x => x.Conflict || x.Status == "Failed" || x.Status == "Blocked" || x.Status == "Suppressed" ||
                x.Status == "Expired" || x.Status == "Unknown")
            .GroupBy(x => new { x.Application, Category = x.Conflict ? "Conflict" : x.Status })
            .Select(g => new { g.Key.Application, g.Key.Category, Count = g.LongCount() })
            .OrderBy(x => x.Application).ThenBy(x => x.Category).Skip(page.Offset).Take(page.Limit).ToArrayAsync(ct);

    private async Task<object[]> UsageRowsAsync(IQueryable<ReportRow> data, string? template, SummaryPage page, CancellationToken ct)
    {
        // The report reader has no access to the catalog. Resolve only local revision identifiers on
        // the application connection and never return unrecognized producer revision strings.
        var catalog = new TemplateCatalog(db, settings).Revisions;
        if (template != null)
        {
            var filter = await catalog.Where(r => r.Key == template).Select(r => r.Id.ToString()).ToArrayAsync(ct);
            data = data.Where(x => x.Revision != null && filter.Contains(x.Revision));
        }
        var rows = await data.GroupBy(x => new
        {
            x.Day,
            x.Application,
            x.Revision,
            Status = DeliveryStates.Contains(x.Status) ? x.Status : "Other"
        }).Select(g => new
        {
            g.Key.Day,
            g.Key.Application,
            g.Key.Revision,
            g.Key.Status,
            Requested = g.Sum(x => (long)x.Requested),
            Sent = g.Sum(x => (long)x.Sent),
            Delivered = g.Sum(x => (long)x.Delivered),
            Read = g.Sum(x => (long)x.Read),
            Failed = g.Sum(x => (long)x.Failed),
            Blocked = g.Sum(x => (long)x.Blocked)
        }).OrderByDescending(x => x.Day).ThenBy(x => x.Application).ThenBy(x => x.Revision).ThenBy(x => x.Status)
            .Skip(page.Offset).Take(page.Limit).ToArrayAsync(ct);
        var ids = rows.Select(x => Guid.TryParseExact(x.Revision, "D", out var id) ? id : Guid.Empty).Distinct().ToArray();
        var names = await catalog.Where(r => ids.Contains(r.Id)).Select(r => new { r.Id, r.Key, r.Number })
            .ToDictionaryAsync(r => r.Id.ToString(), ct);
        return rows.Select(x =>
        {
            var revision = names.GetValueOrDefault(x.Revision ?? "");
            return new
            {
                x.Day,
                x.Application,
                Template = revision?.Key,
                revision?.Number,
                x.Status,
                x.Requested,
                x.Sent,
                x.Delivered,
                x.Read,
                x.Failed,
                x.Blocked
            };
        }).ToArray();
    }
}
