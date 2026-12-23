using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Sankrav.Identity.Client;
using Sankrav.Identity.Contracts;

namespace MessageBridge.Admin;

internal sealed class InvitationMailWorker(IServiceScopeFactory scopes, ILogger<InvitationMailWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var sent = false;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var services = scope.ServiceProvider;
                var client = services.GetRequiredService<IInvitationClient>();
                if (client is not AssignedIdentity { Current: null })
                {
                    sent = await ProcessAsync(services.GetRequiredService<InvitationService>(), client,
                        services.GetRequiredService<CatalogSettings>(), stoppingToken);
                }
            }
            catch (Exception e) when (e is NpgsqlException or DbUpdateException or TimeoutException or InvalidOperationException)
            {
                log.LogWarning("Invitation processing interrupted ({FailureType}).", e.GetType().Name);
            }
            if (!sent)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
        }
    }

    internal static async Task<bool> ProcessAsync(
        InvitationService invitations, IInvitationClient client, CatalogSettings settings, CancellationToken ct)
    {
        var work = await invitations.ClaimMailAsync(ct);
        if (work == null)
        {
            return false;
        }
        var offer = new InvitationReference(work.Id, 1, settings.Scope);
        InvitationStatus? status = null;
        try
        {
            if (work.Cancel && work.ChallengeId == null)
            {
                status = await client.CancelOfferAsync(offer, ct);
            }
            else if (work.ChallengeId is Guid challenge)
            {
                var lookup = new InvitationLookup(offer, challenge);
                status = work.Cancel ? await client.CancelAsync(lookup, ct) : await client.StatusAsync(lookup, ct);
            }
            else
            {
                status = await client.RegisterAsync(new RegisterInvitation(offer, work.Email!, work.Expires, "join"), ct);
            }
        }
        catch (IdentityClientException error) when (error.StatusCode == 409)
        {
            await invitations.CompleteMailAsync(work, null, work.Cancel ? "Cancelled" : "Failed", null, ct);
            return false;
        }
        catch (IdentityClientException error) when (error.StatusCode is 429 or 503)
        {
            work = work with { RetryAfterSeconds = error.RetryAfterSeconds };
        }
        catch (Exception e) when (e is IdentityClientException or HttpRequestException or IOException or TimeoutException
            || e is OperationCanceledException && !ct.IsCancellationRequested)
        {
            // Reuse the exact same offer for retry. Never record provider payloads or recipient details.
        }
        await invitations.CompleteMailAsync(work, status?.ChallengeId, status?.Delivery, status?.MaskedEmail, ct);
        return status != null;
    }
}
