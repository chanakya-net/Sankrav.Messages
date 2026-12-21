using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Sankrav.Identity.Client;
using Sankrav.Identity.Contracts;

namespace MessageBridge.Admin.Tests;

// Only the Identity back channel is substituted. The pinned browser adapter, local policy,
// callback correlation, membership transaction and receipt processing run in the Admin host.
internal sealed class TestInvitationClient(TimeProvider clock) : IInvitationClient
{
    internal const string Mask = "r***i@sankrav.test";
    private readonly Dictionary<InvitationReference, InvitationHandoff> _registered = [];
    private readonly HashSet<InvitationLookup> _invalid = [];
    private readonly HashSet<InvitationReference> _cancelledOffers = [];
    internal RegisterInvitation? Last { get; private set; }
    internal bool Offline { get; set; }
    internal int FailureStatus { get; set; } = 503;
    internal int? RetryAfterSeconds { get; set; }
    internal bool LoseRegistrationReply { get; set; }
    internal List<InvitationReference> OfferCancellations { get; } = [];
    internal int RegistrationAttempts { get; private set; }
    internal bool WasCancelled(InvitationReference offer) => _cancelledOffers.Contains(offer)
        && (!_registered.TryGetValue(offer, out var value) || _invalid.Contains(value.Invitation));
    internal int ResolutionCount { get; private set; }
    internal Func<InvitationEvidence, InvitationEvidence>? Alter { get; set; }

    private void CheckAvailable()
    {
        if (Offline)
        {
            throw new IdentityClientException("unavailable", FailureStatus) { RetryAfterSeconds = RetryAfterSeconds };
        }
    }

    public Task<InvitationStatus> RegisterAsync(RegisterInvitation request, CancellationToken ct)
    {
        RegistrationAttempts++;
        CheckAvailable();
        if (_cancelledOffers.Contains(request.Offer))
        {
            throw new IdentityClientException("cancelled", 409);
        }
        Last = request;
        if (!_registered.TryGetValue(request.Offer, out var handoff))
        {
            var lookup = new InvitationLookup(request.Offer, Guid.NewGuid());
            handoff = new InvitationHandoff(lookup, new string('X', 43));
            _registered.Add(request.Offer, handoff);
        }
        if (LoseRegistrationReply)
        {
            throw new IOException("Synthetic loss after Identity persisted the challenge.");
        }
        return Task.FromResult(new InvitationStatus(request.Offer, handoff.Invitation.ChallengeId, "Queued", Mask));
    }

    public Task<InvitationStatus> StatusAsync(InvitationLookup request, CancellationToken ct)
    {
        CheckAvailable();
        Assert.Equal(request, _registered[request.Offer].Invitation);
        return Task.FromResult(new InvitationStatus(request.Offer, request.ChallengeId, "Submitted", Mask));
    }

    public Task<InvitationStatus> CancelOfferAsync(InvitationReference offer, CancellationToken ct)
    {
        OfferCancellations.Add(offer);
        CheckAvailable();
        _cancelledOffers.Add(offer);
        if (_registered.TryGetValue(offer, out var existing))
        {
            _invalid.Add(existing.Invitation);
        }
        return Task.FromResult(new InvitationStatus(offer, existing?.Invitation.ChallengeId ?? offer.InvitationId, "Cancelled"));
    }

    public Task<InvitationStatus> CancelAsync(InvitationLookup request, CancellationToken ct)
    {
        CheckAvailable();
        Assert.Equal(request, _registered[request.Offer].Invitation);
        _invalid.Add(request);
        return Task.FromResult(new InvitationStatus(request.Offer, request.ChallengeId, "Cancelled", Mask));
    }

    public Task<InvitationEvidence> ResolveAsync(ResolveInvitation request, CancellationToken ct)
    {
        ResolutionCount++;
        CheckAvailable();
        var lookup = request.Handoff.Invitation;
        if (request.Subject != FederatedTestProtocol.Subject("recipient")
            || !_registered.TryGetValue(lookup.Offer, out var issued) || issued != request.Handoff || !_invalid.Add(lookup))
        {
            throw new IdentityClientException("invalid_invitation", 409);
        }
        var evidence = new InvitationEvidence(lookup, FederatedTestProtocol.Issuer, request.Subject,
            request.Sid, request.SecurityRevision, 1, clock.GetUtcNow().AddMinutes(1));
        return Task.FromResult(Alter?.Invoke(evidence) ?? evidence);
    }

    internal static async Task<InvitationHandoff> RegisterAsync(AdminHost host)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var service = sp.GetRequiredService<InvitationService>();
        var client = sp.GetRequiredService<TestInvitationClient>();
        var settings = sp.GetRequiredService<CatalogSettings>();
        var previous = client.Last;
        // A replacement and cancellation may both be due at the same instant.
        for (var i = 0; i < 3 && client.Last == previous; i++)
        {
            await InvitationMailWorker.ProcessAsync(service, client, settings, default);
        }
        var request = Assert.IsType<RegisterInvitation>(client.Last);
        Assert.NotEqual(previous, request);
        Assert.Equal("ravi@sankrav.test", request.Email);
        Assert.Equal(settings.Scope, request.Offer.Workspace);
        return client._registered[request.Offer];
    }
}
