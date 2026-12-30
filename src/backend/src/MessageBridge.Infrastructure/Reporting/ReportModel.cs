using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Infrastructure.Reporting;

public sealed class ChangeNotice
{
    public long Id { get; set; }
    public required string Scope { get; init; }
    public Guid Dispatch { get; init; }
    public DateTimeOffset At { get; init; }
}

public sealed class Checkpoint
{
    public required string Scope { get; init; }
    public long Generation { get; set; }
    public DateTimeOffset AsOf { get; set; }
    public DateTimeOffset? Oldest { get; set; }
}

public sealed class ReportRow
{
    public required string Scope { get; init; }
    public long Generation { get; init; }
    public long? Until { get; set; }
    public DateTimeOffset? Retired { get; set; }
    public Guid Dispatch { get; init; }
    public bool Events { get; init; }
    public DateOnly Day { get; init; }
    public DateTimeOffset Submitted { get; init; }
    public required string Application { get; init; }
    public required string Tenant { get; init; }
    public string? Correlation { get; init; }
    public string? Revision { get; init; }
    public string? Market { get; init; }
    public required string Processing { get; init; }
    public required string Status { get; init; }
    public string? Reason { get; init; }
    public bool Conflict { get; init; }
    public int Requested { get; init; }
    public int Accepted { get; init; }
    public int Sent { get; init; }
    public int Delivered { get; init; }
    public int Read { get; init; }
    public int Failed { get; init; }
    public int Pending { get; init; }
    public int Unknown { get; init; }
    public int Blocked { get; init; }
    public int Suppressed { get; init; }
    public int Retries { get; init; }
    public int Unpriced { get; init; }
    public decimal Estimate { get; init; }
    public decimal Settled { get; init; }
    public decimal Held { get; init; }
    public required string Detail { get; init; }
}

public sealed class Statement
{
    public long Id { get; set; }
    public required string Scope { get; init; }
    public required string Application { get; init; }
    public DateOnly Month { get; init; }
    public int Revision { get; init; }
    public required string Fingerprint { get; init; }
    public required string Source { get; init; }
    public required string Actor { get; init; }
    public DateTimeOffset Recorded { get; init; }
    public decimal Ledger { get; init; }
    public decimal Pending { get; init; }
    public decimal Variance { get; init; }
    public decimal Payable { get; init; }
    public bool Frozen { get; set; }
    public string? ReleasedBy { get; set; }
    public DateTimeOffset? Released { get; set; }
    public string? Reason { get; set; }
}

internal static class ReportModel
{
    internal static void Configure(ModelBuilder model)
    {
        model.Entity<ChangeNotice>().ToTable("report_change").HasIndex(x => new { x.Scope, x.Id });
        model.Entity<Checkpoint>().ToTable("report_checkpoint").HasKey(x => x.Scope);
        var row = model.Entity<ReportRow>().ToTable("report_row");
        row.HasKey(x => new { x.Scope, x.Dispatch, x.Generation, x.Events, x.Day });
        row.HasIndex(x => new { x.Scope, x.Events, x.Day, x.Dispatch });
        row.HasIndex(x => new { x.Scope, x.Application, x.Tenant, x.Submitted, x.Dispatch });
        row.HasIndex(x => new { x.Scope, x.Application, x.Correlation });
        row.HasIndex(x => new { x.Scope, x.Events, x.Submitted, x.Dispatch, x.Day });
        row.HasIndex(x => x.Retired);
        model.Entity<Statement>().ToTable("provider_statement")
            .HasIndex(x => new { x.Scope, x.Month, x.Application, x.Revision }).IsUnique();
        foreach (var type in new[] { typeof(ReportRow), typeof(Statement) })
        {
            foreach (var property in type.GetProperties().Where(p => p.PropertyType == typeof(decimal)))
            {
                model.Entity(type).Property(property.Name).HasPrecision(20, 8);
            }
        }
    }
}
