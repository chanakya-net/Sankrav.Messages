using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Infrastructure.Persistence;

public sealed class WhatsAppDispatch
{
    public Guid Id { get; set; }
    public string? Scope { get; set; }
    public int? CredentialVersion { get; set; }
    public Guid? GrantId { get; set; }
    public int? GrantEpoch { get; set; }
    public Guid? RevisionId { get; set; }
    public string? Variant { get; set; }
    public string? ObjectVersion { get; set; }
    public string? RequestDigest { get; set; }
    public string? Reason { get; set; }
    public DateTimeOffset? NextEligibleAt { get; set; }
    public string? Purpose { get; set; }
    public bool Governed { get; set; }
    public bool Priced { get; set; }
    public DateTimeOffset? PrepareUntil { get; set; }
    public bool SimulatedHold { get; set; }
    public bool Legacy { get; set; }
    public bool ProjectionDue { get; set; } = true;
    public int Conflicts { get; set; }
    public Guid ProcessingId { get; set; }
    public required string ApplicationId { get; set; }
    public required string TenantId { get; set; }
    public required string TransactionReference { get; set; }
    public required string DestinationDigest { get; set; }
    public required string TemplateRevision { get; set; }
    public required string Locale { get; set; }
    public required string Policy { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public string State { get; set; } = "Submitting";
    public int Version { get; set; } = 1;

    internal static void Configure(ModelBuilder model)
    {
        var dispatch = model.Entity<WhatsAppDispatch>();
        dispatch.ToTable("whatsapp_dispatch");
        dispatch.HasIndex(x => new { x.Scope, x.ApplicationId, x.Id });
        dispatch.HasIndex(x => new { x.Scope, x.ProjectionDue, x.Id });
        dispatch.HasIndex(x => new { x.Scope, x.TransactionReference });
        dispatch.HasOne<MessageProcessingRecord>().WithOne().HasForeignKey<WhatsAppDispatch>(d => d.ProcessingId)
            .OnDelete(DeleteBehavior.Restrict);
        dispatch.Property(d => d.Version).IsConcurrencyToken();

        var attempt = model.Entity<WhatsAppAttempt>();
        attempt.ToTable("whatsapp_attempt");
        attempt.HasOne<WhatsAppDispatch>().WithMany().HasForeignKey(a => a.DispatchId);
        attempt.HasKey(a => new { a.DispatchId, a.Number });
        attempt.HasIndex(a => new { a.StartedAt, a.DispatchId });
        attempt.HasIndex(a => a.CallbackReference).IsUnique();
        attempt.HasIndex(a => new { a.SenderId, a.ProviderId }).IsUnique()
            .HasFilter("\"ProviderId\" IS NOT NULL");

        var payload = model.Entity<ProtectedWhatsAppPayload>();
        payload.ToTable("whatsapp_retry_payload");
        payload.HasKey(p => p.DispatchId);
        payload.HasOne<WhatsAppDispatch>().WithOne().HasForeignKey<ProtectedWhatsAppPayload>(p => p.DispatchId);
        payload.HasIndex(p => p.ExpiresAt);
    }
}

public sealed class WhatsAppAttempt
{
    public Guid DispatchId { get; set; }
    public int Number { get; set; }
    public Guid CallbackReference { get; set; }
    public required string SenderId { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset LeaseUntil { get; set; }
    public DateTimeOffset? NextEligibleAt { get; set; }
    public string Result { get; set; } = "Submitting";
    public string? ProviderId { get; set; }
    public DateTimeOffset? AcceptedAt { get; set; }
    public string? ProviderStatus { get; set; }
    public string? ErrorCode { get; set; }
    public int? ProviderCode { get; set; }
    public int? ProviderSubcode { get; set; }
    public string? TraceReference { get; set; }
}

internal sealed class ProtectedWhatsAppPayload
{
    public Guid DispatchId { get; set; }
    public required byte[] Ciphertext { get; set; }
    public int KeyVersion { get; set; } = 1;
    public DateTimeOffset ExpiresAt { get; set; }
}
