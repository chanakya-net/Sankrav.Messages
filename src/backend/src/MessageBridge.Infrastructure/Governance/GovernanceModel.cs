using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Infrastructure.Governance;

public sealed class DispatchRules
{
    public Dictionary<string, string> MerchantParameters { get; set; } = [];
    public bool Enabled { get; set; }
    public string? MigrationApplication { get; set; }
    public string Notice { get; set; } = "";
    public int ConsentDays { get; set; }
    /// <summary>Consents end only on the date the product sent. The age limit in ConsentDays is ignored.</summary>
    public bool ConsentUntilEndDate { get; set; }
    public string[] StopPhrases { get; set; } = ["STOP"];
    public Dictionary<string, string> StopButtons { get; set; } = [];
    public Dictionary<string, string> Issuers { get; set; } = [];
    public string[] LinkedTemplates { get; set; } = [];
    public string[] PreviousDigestVariables { get; set; } = [];
    public int SenderPerSecond { get; set; }
    public int RecipientPerMinute { get; set; }
    public Dictionary<string, Dictionary<string, string>> Merchants { get; set; } = [];
    public Dictionary<string, Capacity> Limits { get; set; } = [];
    public Rate[] Rates { get; set; } = [];
}

public sealed record Capacity(int Application, int Merchant);
public sealed record Rate(string Prefix, string Version, decimal Ceiling, DateTimeOffset Start,
    DateTimeOffset End, DateTimeOffset FreshUntil)
{
    public string Market { get; init; } = "";
    public string Category { get; init; } = "Utility";
    public string Tier { get; init; } = "Standard";
    public string Source { get; init; } = "Configured";
    public string Currency { get; init; } = "INR";
    public decimal TaxPercent { get; init; }
    public decimal Fee { get; init; }
}

internal sealed class ContactFact
{
    public required string Scope { get; init; }
    public required string Event { get; init; }
    public required string Fingerprint { get; init; }
    public required string Kind { get; init; }
    public required string Recipient { get; init; }
    public string App { get; init; } = "";
    public string Tenant { get; init; } = "";
    public string Purpose { get; init; } = "";
    public string Reference { get; init; } = "";
    public string Notice { get; init; } = "";
    public string Source { get; init; } = "";
    public DateTimeOffset Effective { get; init; }
    public DateTimeOffset? Until { get; init; }
    public DateTimeOffset Recorded { get; init; }
    public string? Renewal { get; init; }
    public bool Late { get; init; }
}

internal sealed class Permit
{
    public required string Scope { get; init; }
    public required string Bucket { get; init; }
    public long Window { get; set; }
    public int Count { get; set; }
}

internal sealed class ReadyWork
{
    public Guid DispatchId { get; init; }
    public required string Scope { get; init; }
    public required string App { get; init; }
    public required string Merchant { get; init; }
    public DateTimeOffset Due { get; set; }
    public required byte[] Envelope { get; init; }
    public int KeyVersion { get; init; }
}

internal sealed class Turn
{
    public required string Scope { get; init; }
    public required string Group { get; init; }
    public string Last { get; set; } = "";
}

public sealed class Allocation
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Scope { get; init; }
    public required string App { get; init; }
    public DateTimeOffset Start { get; init; }
    public DateTimeOffset End { get; init; }
    public decimal Limit { get; set; }
    public decimal Held { get; set; }
    public decimal Settled { get; set; }
    public decimal? Renewal { get; set; }
    public bool Paused { get; set; }
    public string? Freeze { get; set; }
    /// <summary>Funded only through application prices, while the global dispatch rules were off.</summary>
    public bool PricingOnly { get; set; }
    public int Version { get; set; }
    public decimal Available => Limit - Settled - Held;
    public int Threshold => Limit <= 0 ? 0 : Available <= 0 ? 100 :
        Available <= Limit * 0.05m ? 95 : Available <= Limit * 0.2m ? 80 : 0;
}

internal sealed class Coverage
{
    public Guid DispatchId { get; init; }
    public int Attempt { get; init; }
    public Guid Period { get; init; }
    public decimal Amount { get; init; }
    public required string Price { get; init; }
    /// <summary>Meta's charge before tax. Null when the reserved amount is already the provider rate.</summary>
    public decimal? Cost { get; init; }
    public decimal? CostTax { get; init; }
    public DateTimeOffset Created { get; init; }
    public string? Outcome { get; set; }
}

public sealed class Posting
{
    public long Id { get; init; }
    public Guid Period { get; init; }
    public required string Operation { get; init; }
    public required string Actor { get; init; }
    public required string Reason { get; init; }
    public required string Kind { get; init; }
    public long? OriginalEntry { get; init; }
    public string? Evidence { get; init; }
    public string? Digest { get; init; }
    public Guid? DispatchId { get; init; }
    public int? Attempt { get; init; }
    public string? Price { get; init; }
    public decimal AllocationDelta { get; init; }
    public decimal HeldDelta { get; init; }
    public decimal SettledDelta { get; init; }
    public decimal Before { get; init; }
    public decimal After { get; init; }
    public DateTimeOffset Recorded { get; init; }
    public required int[] Alerts { get; init; }
    public required string Receipt { get; init; }
}

internal static class GovernanceModel
{
    internal static void Configure(ModelBuilder model)
    {
        model.Entity<IdentitySecret>().ToTable("dispatch_identity").HasKey(x => x.Scope);
        var contacts = model.Entity<ContactFact>().ToTable("contact_fact");
        contacts.HasKey(x => new { x.Scope, x.Event });
        contacts.HasIndex(x => new { x.Scope, x.Recipient, x.Kind });
        contacts.HasIndex(x => new { x.Scope, x.App, x.Tenant, x.Reference });
        contacts.HasIndex(x => new { x.Scope, x.Recorded });
        model.Entity<Permit>().ToTable("dispatch_permit").HasKey(x => new { x.Scope, x.Bucket });
        model.Entity<Turn>().ToTable("dispatch_turn").HasKey(x => new { x.Scope, x.Group });
        var work = model.Entity<ReadyWork>().ToTable("dispatch_ready");
        work.HasKey(x => x.DispatchId);
        work.HasIndex(x => new { x.Scope, x.Due, x.App, x.Merchant });
        work.HasOne<WhatsAppDispatch>().WithOne().HasForeignKey<ReadyWork>(x => x.DispatchId);
        var periods = model.Entity<Allocation>().ToTable("spending_period");
        periods.HasIndex(x => new { x.Scope, x.App, x.Start }).IsUnique();
        periods.Property(x => x.Version).IsConcurrencyToken();
        var holds = model.Entity<Coverage>().ToTable("spending_hold");
        holds.HasKey(x => new { x.DispatchId, x.Attempt });
        holds.HasOne<WhatsAppAttempt>().WithOne().HasForeignKey<Coverage>(x => new { x.DispatchId, x.Attempt });
        holds.HasOne<Allocation>().WithMany().HasForeignKey(x => x.Period).OnDelete(DeleteBehavior.Restrict);
        holds.HasIndex(x => new { x.Period, x.Outcome, x.Created });
        var ledger = model.Entity<Posting>().ToTable("spending_ledger");
        ledger.HasOne<Allocation>().WithMany().HasForeignKey(x => x.Period).OnDelete(DeleteBehavior.Restrict);
        ledger.HasIndex(x => new { x.Period, x.Operation }).IsUnique();
        ledger.HasIndex(x => new { x.Period, x.Id });
        model.Entity<MetaRate>().ToTable("meta_rate").HasIndex(x => new { x.Scope, x.Prefix, x.Category, x.Start });
        foreach (var entity in new[] { typeof(Allocation), typeof(Coverage), typeof(Posting), typeof(MetaRate), typeof(Catalog.Product) })
        {
            foreach (var prop in entity.GetProperties().Where(p => p.CanWrite && (Nullable.GetUnderlyingType(p.PropertyType)
                ?? p.PropertyType) == typeof(decimal)))
            {
                model.Entity(entity).Property(prop.Name).HasPrecision(20, 8);
            }
        }
    }
}
