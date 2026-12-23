using Microsoft.AspNetCore.WebUtilities;
using Sankrav.Identity.Client;
using Sankrav.Identity.Contracts;

namespace MessageBridge.Admin.Tests;

internal sealed class FederatedTestProtocol(TimeProvider clock) : IIdentityProtocolClient, IProductIdentityClient
{
    internal const string Origin = "https://messages.sankrav.test:5187";
    internal const string Issuer = "https://accounts.sankrav.test:8443";
    internal const string Product = "messages-sim";
    internal const string Client = "messages-sim-web-local";
    internal string[] Methods { get; set; } = ["pwd", "mfa", "totp"];
    internal bool FailStatus { get; set; }
    private readonly HashSet<string> _terminated = [];
    private readonly Dictionary<string, (string Subject, long Expires)> _sessions = [];

    internal static string Subject(string alias) => "subject-" + alias;

    public Task<Uri> CreateAuthorizationAsync(AuthorizationRequest request, CancellationToken cancellationToken)
    {
        var url = QueryHelpers.AddQueryString(Issuer + "/connect/authorize", "state", request.State);
        return Task.FromResult(new Uri(url));
    }

    public Task<IdentityResult> RedeemAsync(CodeRedemption request, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var result = new IdentityResult(Issuer, Client, Subject(request.Code), Guid.NewGuid().ToString("N"),
            now.ToUnixTimeSeconds(), now.AddHours(2).ToUnixTimeSeconds(), request.Nonce,
            now.ToUnixTimeSeconds(), Methods, 1);
        lock (_terminated)
        {
            _sessions.Add(result.Sid, (result.Sub, result.Exp));
        }
        return Task.FromResult(result);
    }

    public Task<StatusCheck> CheckAsync(StatusRequest request, CancellationToken cancellationToken)
    {
        if (FailStatus)
        {
            throw new IdentityClientException("unavailable");
        }
        var now = clock.GetUtcNow();
        lock (_terminated)
        {
            var items = request.Items.Select(binding => _terminated.Contains(binding.Sid)
                || !_sessions.TryGetValue(binding.Sid, out var session) || session.Subject != binding.Sub
                || session.Expires <= now.ToUnixTimeSeconds()
                ? new Status(false)
                : new Status(true, 1, session.Expires, 1)).ToArray();
            return Task.FromResult(new StatusCheck(items, now));
        }
    }

    public Task<Receipt> SignalAsync(Signal request, CancellationToken cancellationToken) => Task.FromResult(new Receipt(request.Id, true));

    public Task<Receipt> TerminateAsync(Binding request, CancellationToken cancellationToken)
    {
        lock (_terminated)
        {
            _terminated.Add(request.Sid);
        }
        return Task.FromResult(new Receipt(request.Sid, true));
    }

    public Task<Snapshot> ReadSnapshotAsync(SnapshotRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new Snapshot([]));

    public Task ApplyReceiptAsync(ApplicationReceipt request, CancellationToken cancellationToken) => Task.CompletedTask;
}

internal sealed class FederatedTestCredentials : IIdentityCredentialSource
{
    public ValueTask<string> GetAsync(string reference, CancellationToken cancellationToken) =>
        ValueTask.FromResult("synthetic-identity-credential");
}
