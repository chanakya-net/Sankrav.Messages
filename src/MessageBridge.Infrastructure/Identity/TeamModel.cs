using System.Text.Json.Serialization;
using MessageBridge.Infrastructure.Catalog;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Infrastructure.Identity;

public sealed record InvitationIntent(Guid Id, long Version);

public sealed class OperatorInvitation
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Scope { get; init; }
    public required string Issuer { get; init; }
    public required string Product { get; init; }
    public required string ClientId { get; init; }
    public required string Alias { get; init; }
    public string Role { get; init; } = "TemplateManager";
    public Guid CreatorId { get; init; }
    public long CreatorVersion { get; init; }
    public DateTimeOffset Created { get; init; }
    public DateTimeOffset Expires { get; init; }
    [JsonIgnore] public byte[]? Verifier { get; set; }
    public string State { get; set; } = "Open";
    public long Version { get; set; } = 1;
    public DateTimeOffset? Closed { get; set; }
    public Guid? AccountId { get; set; }
    [JsonIgnore] public string? ProtectedMail { get; set; }
    public string? Delivery { get; set; }
    public int MailAttempts { get; set; }
    public DateTimeOffset? MailDue { get; set; }
    public Guid? ReplacementId { get; set; }
}

public sealed class InvitationFailure
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Scope { get; init; }
    public Guid? InvitationId { get; init; }
    public required string SourceHash { get; init; }
    public DateTimeOffset At { get; init; }
}

public sealed class AccessEvent
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Scope { get; init; }
    public Guid? ActorId { get; init; }
    public required string Actor { get; init; }
    public Guid? TargetId { get; init; }
    public Guid? InvitationId { get; init; }
    public Guid? OperationId { get; init; }
    public string? InputHash { get; init; }
    public string? Role { get; init; }
    public string? Previous { get; init; }
    public required string State { get; init; }
    public string? Reason { get; init; }
    public DateTimeOffset At { get; init; }
}

internal static class TeamModel
{
    internal static void Configure(ModelBuilder model)
    {
        var account = model.Entity<OperatorAccount>();
        account.Property(a => a.AccessVersion).HasDefaultValue(1L).IsConcurrencyToken();
        account.ToTable(t => t.HasCheckConstraint("CK_OperatorAccess", """
            "AccessVersion" > 0 AND ("Role" IS NULL OR "Role" IN ('Admin','TemplateManager'))
            """));
        var invite = model.Entity<OperatorInvitation>();
        invite.HasIndex(i => new { i.Scope, i.Alias }).IsUnique().HasFilter("\"State\" = 'Open'");
        invite.HasIndex(i => new { i.Scope, i.State, i.Expires });
        invite.HasIndex(i => new { i.Scope, i.MailDue }).HasFilter("\"Delivery\" = 'Queued'");
        invite.ToTable(t => t.HasCheckConstraint("CK_InvitationMail", """
            ("Delivery" IS NULL OR "Delivery" IN ('Queued', 'Submitted', 'Failed', 'Cancelled'))
            AND (("Delivery" IS NOT DISTINCT FROM 'Queued' AND "State" = 'Open'
                  AND "ProtectedMail" IS NOT NULL AND "MailDue" IS NOT NULL)
              OR ("Delivery" IS DISTINCT FROM 'Queued' AND "ProtectedMail" IS NULL AND "MailDue" IS NULL))
            """));
        invite.Property(i => i.Version).IsConcurrencyToken();
        invite.HasOne<OperatorAccount>().WithMany().HasForeignKey(i => new { i.Scope, i.CreatorId })
            .HasPrincipalKey(a => new { a.Scope, a.Id }).OnDelete(DeleteBehavior.Restrict);
        invite.HasOne<OperatorAccount>().WithMany().HasForeignKey(i => new { i.Scope, i.AccountId })
            .HasPrincipalKey(a => new { a.Scope, a.Id }).OnDelete(DeleteBehavior.Restrict);
        invite.ToTable(t => t.HasCheckConstraint("CK_InvitationState", """
            "Role" = 'TemplateManager' AND "Version" > 0 AND "Expires" > "Created" AND
            (("State" = 'Open' AND "Verifier" IS NOT NULL AND "Closed" IS NULL)
            OR ("State" IN ('Accepted','Replaced','Revoked','Expired') AND "Verifier" IS NULL AND "Closed" IS NOT NULL))
            AND ("State" = 'Accepted') = ("AccountId" IS NOT NULL)
            AND ("State" = 'Replaced') = ("ReplacementId" IS NOT NULL)
            """));
        var attempt = model.Entity<IdentityAttempt>();
        attempt.HasOne<OperatorInvitation>().WithMany().HasForeignKey(a => new { a.Scope, a.InvitationId })
            .HasPrincipalKey(i => new { i.Scope, i.Id }).OnDelete(DeleteBehavior.Restrict);
        attempt.ToTable(t => t.HasCheckConstraint("CK_InvitationIntent", """
            ("InvitationId" IS NULL) = ("InvitationVersion" IS NULL)
            """));
        var failures = model.Entity<InvitationFailure>();
        failures.HasIndex(f => new { f.Scope, f.SourceHash, f.At });
        failures.HasIndex(f => new { f.Scope, f.InvitationId, f.At });
        var history = model.Entity<AccessEvent>();
        history.HasIndex(h => new { h.Scope, h.OperationId }).IsUnique();
        history.HasIndex(h => new { h.Scope, h.At });
    }
}
