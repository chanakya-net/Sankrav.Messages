namespace MessageBridge.Contracts.V1;

public sealed record WhatsAppDeliveryStatusV1
{
    public DateTimeOffset? NextEligibleAt { get; init; }
    public Guid? DispatchId { get; init; }
    public string? MessageType { get; init; }
    public required Guid EventId { get; init; }
    public required string Environment { get; init; }
    public required string ApplicationId { get; init; }
    public required string TenantId { get; init; }
    public required string MessageId { get; init; }
    public string? CorrelationId { get; init; }
    public required string State { get; init; }
    public required int ProjectionVersion { get; init; }
    public required DateTimeOffset OccurredAtUtc { get; init; }
    public bool Conflict { get; init; }
    public string? Reason { get; init; }
}
