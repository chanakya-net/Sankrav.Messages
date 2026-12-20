using System.Text.Json.Serialization;

namespace MessageBridge.Infrastructure.Identity;

public sealed class OperatorIdentityLink
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Scope { get; init; }
    public required string Issuer { get; init; }
    public required string Product { get; init; }
    [JsonIgnore] public required string Subject { get; init; }
    public Guid AccountId { get; init; }
    public long Generation { get; set; } = 1;
    public string State { get; set; } = "approved";
    public DateTimeOffset? LinkedAt { get; set; }
    public DateTimeOffset? ProtectedAt { get; set; }
}

public sealed class IdentityProductSubject
{
    public required string Scope { get; init; }
    public required string Issuer { get; init; }
    public required string Product { get; init; }
    [JsonIgnore] public required string Subject { get; init; }
    public long RevisionFloor { get; set; }
    public long StateRevision { get; set; }
    public long ContactVersion { get; set; }
    public long ProfileVersion { get; set; }
    public DateTimeOffset? LogoutFloor { get; set; }
    public string State { get; set; } = "active";
}

public sealed class IdentityStream
{
    public required string Scope { get; init; }
    public required string Issuer { get; init; }
    public required string Product { get; init; }
    public long Position { get; set; }
    public long AcknowledgedBaseline { get; set; }
    public DateTimeOffset? LastSnapshotAt { get; set; }
    public bool Uncertain { get; set; } = true;
    public bool Quarantined { get; set; }
    public string? GapReason { get; set; }
    public DateTimeOffset? GapSince { get; set; }
    public DateTimeOffset? LastReconciled { get; set; }
    public Guid? Lease { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }
}

public sealed class IdentityEnrollment
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Scope { get; init; }
    public required string Issuer { get; init; }
    public required string Product { get; init; }
    [JsonIgnore] public required string Subject { get; init; }
    public DateTimeOffset Created { get; init; }
    public DateTimeOffset Expires { get; init; }
    public string State { get; set; } = "pending";
    public DateTimeOffset? Decided { get; set; }
    public Guid? AccountId { get; set; }
}

public sealed class IdentityAttempt
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Scope { get; init; }
    [JsonIgnore] public required string HandleHash { get; init; }
    [JsonIgnore] public string? ProtectedPayload { get; set; }
    public required string Purpose { get; set; }
    public DateTimeOffset Created { get; init; }
    public DateTimeOffset Expires { get; set; }
    public DateTimeOffset? Claimed { get; set; }
    public DateTimeOffset? Completed { get; set; }
    public Guid? SessionId { get; init; }
    public Guid? InvitationId { get; init; }
    public long? InvitationVersion { get; init; }
    public long? SessionGeneration { get; init; }
}

public sealed class IdentityProof
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Scope { get; init; }
    [JsonIgnore] public required string HandleHash { get; init; }
    public Guid SessionId { get; init; }
    public long LinkGeneration { get; init; }
    public long SecurityRevision { get; init; }
    public required string Operation { get; init; }
    [JsonIgnore] public required string InputDigest { get; init; }
    public required string ResourceVersion { get; init; }
    public required string RequestId { get; init; }
    public DateTimeOffset Expires { get; init; }
    public DateTimeOffset? Consumed { get; set; }
}

public sealed class IdentityEventInbox
{
    public required string Scope { get; init; }
    public required string Issuer { get; init; }
    public required string Product { get; init; }
    public Guid EventId { get; init; }
    public long Position { get; init; }
    [JsonIgnore] public required string Digest { get; init; }
    public DateTimeOffset Received { get; init; }
    public DateTimeOffset? Applied { get; set; }
    public string ApplicationState { get; set; } = "pending";
    public int ApplicationAttempts { get; set; }
    public DateTimeOffset? ApplicationDue { get; set; }
    public Guid? ApplicationLease { get; set; }
    public DateTimeOffset? ApplicationLeaseUntil { get; set; }
    public DateTimeOffset? ReportedAt { get; set; }
}

public sealed class IdentityLogoutInbox
{
    public required string Scope { get; init; }
    public required string Issuer { get; init; }
    public required string ClientId { get; init; }
    public required string Jti { get; init; }
    [JsonIgnore] public required string Digest { get; init; }
    public DateTimeOffset Received { get; init; }
}

public sealed class IdentitySessionTombstone
{
    public required string Scope { get; init; }
    public required string Issuer { get; init; }
    public required string Product { get; init; }
    [JsonIgnore] public required string Sid { get; init; }
    // Empty subject key denotes a provider-authoritative sid-wide revocation.
    [JsonIgnore] public string SubjectKey { get; init; } = "";
    public DateTimeOffset Revoked { get; init; }
    public DateTimeOffset RetainUntil { get; set; }
}

public sealed class IdentitySignalWork
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Scope { get; init; }
    public required string Issuer { get; init; }
    public required string Product { get; init; }
    [JsonIgnore] public required string Subject { get; init; }
    public Guid LinkId { get; init; }
    public long Generation { get; init; }
    public required string Type { get; init; }
    public string State { get; set; } = "pending";
    public DateTimeOffset Created { get; init; }
    public DateTimeOffset Due { get; set; }
    public int Attempts { get; set; }
    public Guid? Lease { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }
    public DateTimeOffset? Committed { get; set; }
}

public sealed class IdentityTerminationWork
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Scope { get; init; }
    public required string Issuer { get; init; }
    public required string Product { get; init; }
    [JsonIgnore] public required string Subject { get; init; }
    [JsonIgnore] public required string Sid { get; init; }
    public string State { get; set; } = "pending";
    public DateTimeOffset Created { get; init; }
    public DateTimeOffset Due { get; set; }
    public int Attempts { get; set; }
    public Guid? Lease { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }
    public DateTimeOffset? Committed { get; set; }
}


public sealed class IdentitySnapshotPosition
{
    public required string Scope { get; init; }
    public required string Issuer { get; init; }
    public required string Product { get; init; }
    public long Position { get; init; }
    public DateTimeOffset Reconciled { get; init; }
}

public sealed class IdentityDeletionReview
{
    public required string Scope { get; init; }
    public required string Issuer { get; init; }
    public required string Product { get; init; }
    [JsonIgnore] public required string Subject { get; init; }
    public required string CaseId { get; init; }
    public long Position { get; init; }
    public DateTimeOffset Received { get; init; }
    public string State { get; set; } = "pending";
}
