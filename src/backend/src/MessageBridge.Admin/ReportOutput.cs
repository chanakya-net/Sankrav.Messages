using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Reporting;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Admin;

internal sealed partial class ReportApi
{
    private static async Task<object> UsageAsync(IQueryable<ReportRow> data, CancellationToken ct) =>
        await data.GroupBy(x => new { x.Application, x.Tenant, x.Day, x.Revision, x.Market })
            .Select(g => new
            {
                g.Key.Application,
                g.Key.Tenant,
                g.Key.Day,
                g.Key.Revision,
                g.Key.Market,
                Requested = g.Sum(x => x.Requested),
                Accepted = g.Sum(x => x.Accepted),
                Sent = g.Sum(x => x.Sent),
                Delivered = g.Sum(x => x.Delivered),
                Read = g.Sum(x => x.Read),
                Failed = g.Sum(x => x.Failed),
                Blocked = g.Sum(x => x.Blocked),
                Unknown = g.Sum(x => x.Unknown),
                Pending = g.Sum(x => x.Pending),
                Suppressed = g.Sum(x => x.Suppressed),
                Retries = g.Sum(x => x.Retries),
                Unpriced = g.Sum(x => x.Unpriced),
                Estimate = g.Sum(x => x.Estimate),
                Held = g.Sum(x => x.Held),
                Settled = g.Sum(x => x.Settled),
                Currency = "INR"
            }).OrderBy(x => x.Day).ToListAsync(ct);

    internal static string Cell(string value)
    {
        var first = value.FirstOrDefault(ch => !char.IsWhiteSpace(ch) && !char.IsControl(ch) && ch != '\uFEFF');
        var prefix = first is '=' or '+' or '-' or '@' ? "'" : "";
        return "\"" + prefix + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    private static string FormatCell(object? value) => value switch
    {
        int or decimal => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)!,
        DateOnly day => Cell(day.ToString("O", System.Globalization.CultureInfo.InvariantCulture)),
        DateTimeOffset time => Cell(time.ToString("O", System.Globalization.CultureInfo.InvariantCulture)),
        _ => Cell(value?.ToString() ?? "")
    };

    private async Task<IResult> ExportAsync<T>(List<T> rows, Selection filters, string actor, Page page, CancellationToken ct)
    {
        var rejected = rows.Count > 10000;
        var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(filters)));
        db.Add(new AuditEntry
        {
            Actor = actor,
            Scope = settings.Scope,
            ApplicationId = filters.Application,
            Action = rejected ? "Export rejected" : "CSV exported",
            Reason = FormattableString.Invariant($"generation {page.Generation}, rows {(rejected ? 0 : rows.Count)}, filters {digest}")
        });
        await db.SaveChangesAsync(ct);
        if (rejected)
        {
            throw new CatalogError(400, "More than 10,000 rows. Narrow the filters.");
        }
        return Results.Stream(async stream =>
        {
            await using var writer = new StreamWriter(stream, new UTF8Encoding(true), leaveOpen: true);
            var columns = typeof(T).GetProperties();
            await writer.WriteAsync((string.Join(',', columns.Select(p => p.Name)) + "\r\n").AsMemory(), ct);
            foreach (var row in rows)
            {
                var fields = columns.Select(column => FormatCell(column.GetValue(row)));
                await writer.WriteAsync((string.Join(',', fields) + "\r\n").AsMemory(), ct);
            }
        }, "text/csv; charset=utf-8", "usage.csv");
    }
}
