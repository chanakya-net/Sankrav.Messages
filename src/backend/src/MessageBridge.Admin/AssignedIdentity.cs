using MessageBridge.Infrastructure.Identity;
using Sankrav.Identity.Client;
using Sankrav.Identity.Contracts;

namespace MessageBridge.Admin;

// One assignment per request or work scope. Resolve lazily so local logout and diagnostics
// still work without Publisher. The SDK's default clients require a live HttpContext.
internal sealed class AssignedIdentity(IdentityRuntime runtime, OperatorProfile expected)
    : IProductIdentityClient, IInvitationClient, IIdentityAssignment
{
    private long? _generation;
    public long? Generation => Current?.Generation;

    internal IdentityRuntimeConnection? Current
    {
        get
        {
            if (runtime.Active is not [var single] || !single.EventConfirmation
                || single.Product != expected.Product || single.ClientId != expected.ClientId
                || _generation != null && _generation != single.Generation)
            {
                return null;
            }
            _generation = single.Generation;
            return single;
        }
    }

    internal IdentityRuntimeConnection RequireCurrent() => Current ?? throw new IdentityClientException("unavailable");

    internal async Task RefreshAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        await runtime.RefreshAsync(timeout.Token);
        RequireCurrent();
    }

    private async Task<T> RunAsync<T>(Func<IdentityRuntimeConnection, Task<T>> operation)
    {
        var result = await operation(RequireCurrent());
        RequireCurrent();
        return result;
    }

    internal Task ReportAsync(long generation, CancellationToken ct)
    {
        var current = RequireCurrent();
        return current.Generation == generation
            ? runtime.ReportSmokeAsync(current, true, ct)
            : throw new IdentityClientException("stale_evidence");
    }

    public Task<StatusCheck> CheckAsync(StatusRequest request, CancellationToken cancellationToken) =>
        RunAsync(c => c.ProductClient.CheckAsync(request, cancellationToken));

    public Task<Receipt> SignalAsync(Signal request, CancellationToken cancellationToken) =>
        RunAsync(c => c.ProductClient.SignalAsync(request, cancellationToken));

    public Task<Receipt> TerminateAsync(Binding request, CancellationToken cancellationToken) =>
        RunAsync(c => c.ProductClient.TerminateAsync(request, cancellationToken));

    public Task<Snapshot> ReadSnapshotAsync(SnapshotRequest request, CancellationToken cancellationToken) =>
        RunAsync(c => c.ProductClient.ReadSnapshotAsync(request, cancellationToken));

    public async Task ApplyReceiptAsync(ApplicationReceipt request, CancellationToken cancellationToken)
    {
        await RequireCurrent().ProductClient.ApplyReceiptAsync(request, cancellationToken);
        RequireCurrent();
    }

    public Task<InvitationStatus> RegisterAsync(RegisterInvitation request, CancellationToken ct) =>
        RunAsync(c => c.Invitations.RegisterAsync(request, ct));

    public Task<InvitationStatus> CancelOfferAsync(InvitationReference offer, CancellationToken ct) =>
        RunAsync(c => c.Invitations.CancelOfferAsync(offer, ct));

    public Task<InvitationStatus> CancelAsync(InvitationLookup request, CancellationToken ct) =>
        RunAsync(c => c.Invitations.CancelAsync(request, ct));

    public Task<InvitationStatus> StatusAsync(InvitationLookup request, CancellationToken ct) =>
        RunAsync(c => c.Invitations.StatusAsync(request, ct));

    public Task<InvitationEvidence> ResolveAsync(ResolveInvitation request, CancellationToken ct) =>
        RunAsync(c => c.Invitations.ResolveAsync(request, ct));
}
