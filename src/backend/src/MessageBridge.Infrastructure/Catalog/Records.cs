using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json;
using System.Text.Json.Serialization;
using MessageBridge.Application.Templates;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Infrastructure.Catalog;

public sealed class OperatorAccount
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string Scope { get; init; }
    public required string Login { get; init; }
    [JsonIgnore] public string? PasswordHash { get; set; }
    public long Generation { get; set; } = 1;
    public bool Enabled { get; set; } = true;
    public string? Role { get; set; }
    public long AccessVersion { get; set; } = 1;
    public DateTimeOffset? EligibleAfter { get; set; }
    public DateTimeOffset? Created { get; set; }
    public DateTimeOffset? Changed { get; set; }
    public string? Creator { get; set; }
    public int Failures { get; set; }
    public DateTimeOffset? LockedUntil { get; set; }
}

public sealed class OperatorSession
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required OperatorAccount Account { get; init; }
    public DateTimeOffset Issued { get; init; }
    public DateTimeOffset LastSeen { get; set; }
    public DateTimeOffset Expires { get; init; }
    public long AccessVersion { get; init; }
    public bool Revoked { get; set; }
    public Guid? IdentityLinkId { get; init; }
    public long? LinkGeneration { get; init; }
    public string? Issuer { get; init; }
    public string? Product { get; init; }
    public string? ClientId { get; init; }
    [JsonIgnore] public string? ProviderSubject { get; init; }
    [JsonIgnore] public string? ProviderSid { get; init; }
    public long? SecurityRevision { get; set; }
    public long? ContactVersion { get; set; }
    public DateTimeOffset? AuthTime { get; init; }
    public DateTimeOffset? StatusVerifiedAt { get; set; }
    public DateTimeOffset? ProviderExpires { get; set; }
    public string[] AuthenticationMethods { get; init; } = [];
    public DateTimeOffset? RevokedAt { get; set; }
    public string? RevocationReason { get; set; }
}

public sealed class Product
{
    public required string Scope { get; init; }
    public required string ApplicationId { get; init; }
    public bool Enabled { get; set; } = true;
    public string? DisplayName { get; set; }
    public string? Description { get; set; }
    public int SettingsVersion { get; set; }
    public int CredentialVersion { get; set; }
    public int? PerSecond { get; set; }
    public int? PerDay { get; set; }
    public int? PerMonth { get; set; }
    public decimal? UtilityPrice { get; set; }
    public decimal? AuthenticationPrice { get; set; }
    public decimal? MarketingPrice { get; set; }
    public bool Priced => UtilityPrice.HasValue && AuthenticationPrice.HasValue && MarketingPrice.HasValue;
    internal decimal? Price(string category) => category switch
    {
        "Utility" => UtilityPrice,
        "Authentication" => AuthenticationPrice,
        "Marketing" => MarketingPrice,
        _ => null
    };
    public DateTimeOffset? AcceptAfter { get; set; }
    public bool Allows(string tenant) => CredentialVersion > 0 ? tenant == "" : Tenants.Contains(tenant);
    public string[] Tenants { get; set; } = [];
    public string[] Prefixes { get; set; } = [];
}

public sealed class Revision
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Scope { get; init; }
    public required string Key { get; init; }
    public required string Locale { get; init; }
    public required string Variant { get; init; }
    public int Number { get; init; }
    public int Version { get; set; } = 1;
    public string ProviderName { get; init; } = "mb_" + Guid.NewGuid().ToString("N");
    public string? ProviderId { get; set; }
    public string Status { get; set; } = "Draft";
    public string? Category { get; set; }
    public string? Reason { get; set; }
    public string? Stop { get; set; }
    public DateTimeOffset Changed { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? Observed { get; set; }
    public DateTimeOffset? NextSync { get; set; }
    public string Name { get; private set; } = "";
    [JsonIgnore] public string Content { get; set; } = "";
    [JsonIgnore] public byte[]? Sample { get; set; }
    public string? SampleType { get; set; }
    [NotMapped]
    public Draft Draft
    {
        get => JsonSerializer.Deserialize<Draft>(Content)!;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            Content = JsonSerializer.Serialize(value);
            Name = value.Name;
        }
    }

    public bool Eligible(DateTimeOffset now, int minutes) =>
        Stop == null && Status == "Approved" && Category is "UTILITY" or "MARKETING" or "AUTHENTICATION"
        && !string.IsNullOrEmpty(ProviderId) && Category == Draft.Category
        && Observed > now.AddMinutes(-minutes) && Observed <= now;
}

public sealed class CatalogOperation
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid RevisionId { get; init; }
    public required string Kind { get; init; }
    public string State { get; set; } = "Queued";
    public string? Error { get; set; }
    public DateTimeOffset Created { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset Due { get; set; } = DateTimeOffset.UtcNow;
    public int Claims { get; set; }
}

public sealed class Grant
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Scope { get; init; }
    public required string ApplicationId { get; init; }
    public required string Key { get; init; }
    public required string Locale { get; init; }
    public required string Variant { get; init; }
    public int Version { get; set; }
    public int Epoch { get; set; }
    public Guid? Current { get; set; }
    public Guid? Scheduled { get; set; }
    public DateTimeOffset? Effective { get; set; }
    public string? ScheduleStatus { get; set; }
    public string? ScheduledBy { get; set; }
}

public sealed class AuditEntry
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Scope { get; init; }
    public required string Actor { get; init; }
    public required string Action { get; init; }
    public Guid? RevisionId { get; init; }
    public string? ApplicationId { get; init; }
    public Guid? Before { get; init; }
    public Guid? After { get; init; }
    public int? Version { get; init; }
    public string? Reason { get; init; }
    public Guid? OperatorId { get; init; }
    public Guid? TraceReference { get; init; }
    public DateTimeOffset At { get; init; } = DateTimeOffset.UtcNow;
}

public sealed class RegisteredFile
{
    public required string Scope { get; init; }
    public required string ApplicationId { get; init; }
    public required string TenantId { get; init; }
    public required string ObjectRef { get; init; }
    public required string ETag { get; init; }
    public required string Sha256 { get; init; }
    public required string Mime { get; init; }
    public required string Filename { get; init; }
    public required long Length { get; init; }
    public required DateTimeOffset Expires { get; init; }
    public bool Clean { get; set; }
}

public sealed class MediaPreparation
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid DispatchId { get; init; }
    public required string Sender { get; init; }
    public required string Digest { get; init; }
    public string? MediaId { get; set; }
    public DateTimeOffset Expires { get; set; }
    public string State { get; set; } = "Uploading";
}

internal static class CatalogModel
{
    internal static void Configure(ModelBuilder model)
    {
        model.Entity<OperatorAccount>().HasIndex(a => new { a.Scope, a.Login }).IsUnique();
        model.Entity<OperatorSession>().HasIndex(s => s.Expires);
        model.Entity<Product>().HasKey(p => new { p.Scope, p.ApplicationId });
        var key = model.Entity<ApplicationKey>();
        key.HasKey(k => new { k.Scope, k.ApplicationId, k.Version });
        key.HasOne<Product>().WithMany().HasForeignKey(k => new { k.Scope, k.ApplicationId });
        key.HasIndex(k => k.BrokerUser).IsUnique();
        key.HasIndex(k => k.ReadHash).IsUnique();
        key.HasIndex(k => k.ControlHash).IsUnique();
        var rev = model.Entity<Revision>();
        rev.Property(r => r.Name).HasComputedColumnSql("COALESCE(\"Content\"::jsonb ->> 'Name', '')", stored: true);
        rev.HasIndex(r => new { r.Scope, r.Key, r.Locale, r.Variant, r.Number }).IsUnique();
        rev.HasIndex(r => new { r.Scope, r.ProviderName, r.Locale }).IsUnique();
        rev.HasIndex(r => new { r.Scope, r.ProviderId, r.Locale }).IsUnique();
        rev.Property(r => r.Version).IsConcurrencyToken();
        var op = model.Entity<CatalogOperation>();
        op.HasOne<Revision>().WithMany().HasForeignKey(o => o.RevisionId);
        op.HasIndex(o => o.RevisionId).HasFilter("\"Kind\" = 'Create'").IsUnique();
        op.HasIndex(o => o.Due);
        model.Entity<AuditEntry>().HasIndex(a => new { a.Scope, a.RevisionId, a.At });
        model.Entity<AuditEntry>().HasIndex(a => new { a.Scope, a.At });
        var grant = model.Entity<Grant>();
        grant.HasOne<Product>().WithMany().HasForeignKey(g => new { g.Scope, g.ApplicationId });
        grant.HasIndex(g => new { g.Scope, g.ApplicationId, g.Key, g.Locale, g.Variant }).IsUnique();
        grant.Property(g => g.Version).IsConcurrencyToken();
        grant.HasOne<Revision>().WithMany().HasForeignKey(g => new { g.Scope, g.Key, g.Locale, g.Variant, g.Current })
            .HasPrincipalKey(r => new { r.Scope, r.Key, r.Locale, r.Variant, r.Id });
        grant.HasOne<Revision>().WithMany().HasForeignKey(g => new { g.Scope, g.Key, g.Locale, g.Variant, g.Scheduled })
            .HasPrincipalKey(r => new { r.Scope, r.Key, r.Locale, r.Variant, r.Id });
        var file = model.Entity<RegisteredFile>();
        file.HasKey(f => new { f.Scope, f.ApplicationId, f.TenantId, f.ObjectRef });
        file.HasOne<Product>().WithMany().HasForeignKey(f => new { f.Scope, f.ApplicationId });
        var dispatch = model.Entity<WhatsAppDispatch>();
        dispatch.HasOne<Grant>().WithMany().HasForeignKey(d => new { d.Scope, d.ApplicationId, d.GrantId })
            .HasPrincipalKey(g => new { g.Scope, g.ApplicationId, g.Id });
        dispatch.HasOne<Revision>().WithMany().HasForeignKey(d => new { d.Scope, d.RevisionId })
            .HasPrincipalKey(r => new { r.Scope, r.Id });
        model.Entity<MediaPreparation>().HasOne<WhatsAppDispatch>().WithMany().HasForeignKey(m => m.DispatchId);
    }
}
