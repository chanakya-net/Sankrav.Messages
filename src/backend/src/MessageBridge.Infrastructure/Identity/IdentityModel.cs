using MessageBridge.Infrastructure.Catalog;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace MessageBridge.Infrastructure.Identity;

internal static class IdentityModel
{
    internal static void Configure(ModelBuilder model)
    {
        TeamModel.Configure(model);
        model.Entity<OperatorAccount>().Property(a => a.Generation).HasDefaultValue(1L).IsConcurrencyToken();
        var session = model.Entity<OperatorSession>();
        session.HasOne<OperatorIdentityLink>().WithMany().HasForeignKey(s => s.IdentityLinkId).OnDelete(DeleteBehavior.Restrict);
        session.HasIndex(s => new { s.Issuer, s.Product, s.ProviderSid }).HasFilter("\"Revoked\" = false");
        session.HasIndex(s => new { s.Issuer, s.Product, s.ProviderSubject }).HasFilter("\"Revoked\" = false");
        session.Property(s => s.AuthenticationMethods).HasDefaultValueSql("ARRAY[]::text[]").Metadata.SetValueComparer(
            new ValueComparer<string[]>(
                (a, b) => ReferenceEquals(a, b) || (a != null && b != null && a.SequenceEqual(b)),
                a => a.Aggregate(0, (hash, value) => HashCode.Combine(hash, value)),
                a => a.ToArray()));
        var link = model.Entity<OperatorIdentityLink>();
        link.HasOne<OperatorAccount>().WithMany().HasForeignKey(s => new { s.Scope, s.AccountId })
            .HasPrincipalKey(a => new { a.Scope, a.Id }).OnDelete(DeleteBehavior.Restrict);
        link.HasIndex(l => new { l.Scope, l.Issuer, l.Subject }).IsUnique();
        link.HasIndex(l => new { l.Scope, l.AccountId }).IsUnique()
            .HasFilter("\"State\" NOT IN ('disabled', 'disconnected')");
        model.Entity<IdentityProductSubject>().HasKey(s => new { s.Scope, s.Issuer, s.Product, s.Subject });
        model.Entity<IdentityStream>().HasKey(s => new { s.Scope, s.Issuer, s.Product });
        ConfigureAdmission(model);
        var inbox = model.Entity<IdentityEventInbox>();
        inbox.HasKey(e => new { e.Scope, e.Issuer, e.Product, e.EventId });
        inbox.HasIndex(e => new { e.Scope, e.Issuer, e.Product, e.Position }).IsUnique();
        inbox.Property(e => e.ApplicationState).HasDefaultValue("pending");
        inbox.HasIndex(e => new { e.Scope, e.Issuer, e.Product, e.ApplicationState, e.ApplicationDue });
        model.Entity<IdentitySnapshotPosition>().HasKey(p => new { p.Scope, p.Issuer, p.Product, p.Position });
        model.Entity<IdentityDeletionReview>().HasKey(r => new { r.Scope, r.Issuer, r.Product, r.CaseId, r.Subject });
        model.Entity<IdentityLogoutInbox>().HasKey(l => new { l.Scope, l.Issuer, l.ClientId, l.Jti });
        model.Entity<IdentityLogoutInbox>().HasIndex(l => new { l.Scope, l.Received });
        model.Entity<IdentitySessionTombstone>().HasKey(t => new { t.Scope, t.Issuer, t.Product, t.Sid, t.SubjectKey });
        model.Entity<IdentitySessionTombstone>().HasIndex(t => t.RetainUntil);
        var signal = model.Entity<IdentitySignalWork>();
        signal.HasIndex(w => new { w.LinkId, w.Generation, w.Type }).IsUnique();
        signal.HasIndex(w => new { w.Scope, w.State, w.Due });
        var termination = model.Entity<IdentityTerminationWork>();
        termination.HasIndex(w => new { w.Scope, w.Issuer, w.Product, w.Subject, w.Sid }).IsUnique();
        termination.HasIndex(w => new { w.Scope, w.State, w.Due });
    }

    private static void ConfigureAdmission(ModelBuilder model)
    {
        var activation = model.Entity<IdentityActivation>();
        activation.HasIndex(a => new { a.Scope, a.Issuer, a.Product, a.ClientId, a.Generation, a.Subject }).IsUnique();
        activation.HasIndex(a => new { a.Scope, a.Expires });
        var request = model.Entity<IdentityEnrollment>();
        request.HasIndex(r => new { r.Scope, r.Issuer, r.Product, r.Subject }).IsUnique()
            .HasFilter("\"State\" = 'pending'");
        request.HasIndex(r => new { r.Scope, r.State, r.Expires });
        var attempt = model.Entity<IdentityAttempt>();
        attempt.HasIndex(a => new { a.Scope, a.HandleHash }).IsUnique();
        attempt.HasIndex(a => a.Expires);
        var proof = model.Entity<IdentityProof>();
        proof.HasIndex(p => new { p.Scope, p.HandleHash }).IsUnique();
        proof.HasIndex(p => p.Expires);
    }
}
