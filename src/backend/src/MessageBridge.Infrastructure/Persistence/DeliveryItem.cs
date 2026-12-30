using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Infrastructure.Persistence;

public sealed class DeliveryItem
{
    public bool? Billable { get; set; }
    public required string Id { get; set; }
    public required string Scope { get; set; }
    public string? TemplateLocale { get; set; }
    public string? Sender { get; set; }
    public string? ProviderId { get; set; }
    public Guid? Reference { get; set; }
    public required string Kind { get; set; }
    public int? Code { get; set; }
    public DateTimeOffset? ProviderTime { get; set; }
    public DateTimeOffset Received { get; set; }
    public string Match { get; set; } = "Waiting";
    public Guid? DispatchId { get; set; }
    public int? Attempt { get; set; }
    public DateTimeOffset Due { get; set; }
    public bool Alerted { get; set; }

    internal static void Configure(ModelBuilder model)
    {
        var items = model.Entity<DeliveryItem>();
        items.ToTable("delivery_inbox");
        items.HasIndex(x => new { x.Scope, x.Match, x.Due });
        items.HasIndex(x => new { x.DispatchId, x.ProviderTime });
        items.HasIndex(x => new { x.Scope, x.ProviderId, x.Sender });
        var views = model.Entity<DeliveryView>();
        views.ToTable("delivery_view");
        views.HasKey(x => x.DispatchId);
        views.HasOne<WhatsAppDispatch>().WithOne().HasForeignKey<DeliveryView>(x => x.DispatchId).OnDelete(DeleteBehavior.Restrict);
        views.Property(x => x.Revision).IsConcurrencyToken();
        var events = model.Entity<DeliveryEvent>();
        events.ToTable("delivery_outbox");
        events.HasIndex(e => e.Published).HasFilter("\"Published\" IS NOT NULL");
        events.HasIndex(e => new { e.Scope, e.Created }).HasFilter("\"Published\" IS NULL");
        items.HasIndex(i => i.Received).HasFilter("\"Match\" IN ('Scheduled', 'Quarantined')");
        model.Entity<WhatsAppAttempt>().HasIndex(a => a.LeaseUntil).HasFilter("\"Result\" = 'Submitting'");
        events.Property(x => x.Tries).IsConcurrencyToken();
        events.HasIndex(x => new { x.DispatchId, x.Version }).IsUnique();
        events.HasIndex(x => new { x.Scope, x.Published, x.Due });
        var links = model.Entity<DeliveryLink>();
        links.ToTable("delivery_link");
        links.Property(x => x.State).IsConcurrencyToken();
        links.HasIndex(x => x.ParentId).IsUnique();
        links.HasIndex(x => x.PreviewId).IsUnique();
        links.HasIndex(x => new { x.Scope, x.State, x.Due });
        var incidents = model.Entity<SenderIncident>();
        incidents.ToTable("sender_incident");
        incidents.HasIndex(x => new { x.Scope, x.Sender }).IsUnique().HasFilter("\"Resumed\" IS NULL");
        model.Entity<WhatsAppAttempt>().HasIndex(a => a.NextEligibleAt);
        var reviews = model.Entity<DeliveryReview>();
        reviews.HasIndex(r => r.At).HasFilter("\"Action\" = 'Preview'");
        reviews.HasIndex(r => r.At, "IX_delivery_review_At_All");
        reviews.ToTable("delivery_review");
        reviews.HasIndex(x => new { x.DispatchId, x.At });
    }
}

public sealed class DeliveryView
{
    public Guid DispatchId { get; set; }
    public required string State { get; set; }
    public string? Reason { get; set; }
    public bool Conflict { get; set; }
    public int Version { get; set; }
    public int Revision { get; set; }
    public DateTimeOffset? NextEligibleAt { get; set; }
    public int SourceVersion { get; set; }
    public DateTimeOffset Updated { get; set; }
}

public sealed class DeliveryEvent
{
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    internal System.Text.Json.JsonDocument? TraceMetadata { get; set; }
    public Guid Id { get; set; }
    public Guid DispatchId { get; set; }
    public int Version { get; set; }
    public required string Scope { get; set; }
    public required string Application { get; set; }
    public required string Payload { get; set; }
    public DateTimeOffset Due { get; set; }
    public DateTimeOffset Created { get; set; }
    public DateTimeOffset? Published { get; set; }
    public int Tries { get; set; }
}

public sealed class DeliveryReview
{
    public Guid Id { get; set; }
    public Guid DispatchId { get; set; }
    public required string Actor { get; set; }
    public required string Reason { get; set; }
    public required string Action { get; set; }
    public DateTimeOffset At { get; set; }
    public int Revision { get; set; }
}

public sealed class DeliveryLink
{
    public Guid Id { get; set; }
    public Guid ParentId { get; set; }
    public Guid PreviewId { get; set; }
    public required string Scope { get; set; }
    public required string Actor { get; set; }
    public required string Reason { get; set; }
    public DateTimeOffset Acknowledged { get; set; }
    public int Revision { get; set; }
    public string State { get; set; } = "Pending";
    public DateTimeOffset Due { get; set; }
}

public sealed class SenderIncident
{
    public Guid Id { get; set; }
    public required string Scope { get; set; }
    public required string Sender { get; set; }
    public int Code { get; set; }
    public DateTimeOffset Opened { get; set; }
    public DateTimeOffset? Resumed { get; set; }
    public string? Actor { get; set; }
    public string? Reason { get; set; }
}
