namespace MessageBridge.Contracts.V2;

public sealed record ContactEnvelope(byte[] Payload);

public sealed record ContactUpdate(string EventId, string Kind, string Tenant, string Purpose, string Reference,
    DateTimeOffset Effective)
{
    public string Recipient { get; init; } = "";
    public string Notice { get; init; } = "";
    public string Source { get; init; } = "";
    public DateTimeOffset? Until { get; init; }
    public string? Renewal { get; init; }
}
