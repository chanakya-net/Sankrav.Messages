using MessageBridge.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MessageBridge.Admin;

internal sealed class InvitationMailWorker(IServiceScopeFactory scopes, IInvitationMailer mailer,
    ILogger<InvitationMailWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var sent = false;
            try
            {
                if (mailer.Configured)
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var invitations = scope.ServiceProvider.GetRequiredService<InvitationService>();
                    sent = await ProcessAsync(invitations, mailer, stoppingToken);
                }
            }
            catch (Exception e) when (e is NpgsqlException or DbUpdateException or TimeoutException or InvalidOperationException)
            {
                log.LogWarning("Invitation mail processing interrupted ({FailureType}).", e.GetType().Name);
            }
            if (!sent)
            {
                await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
            }
        }
    }

    internal static async Task<bool> ProcessAsync(InvitationService invitations, IInvitationMailer transport, CancellationToken ct)
    {
        var mail = await invitations.ClaimMailAsync(ct);
        if (mail == null)
        {
            return false;
        }
        var submitted = false;
        try
        {
            await transport.SendAsync(mail.Email, mail.Link, mail.Expires, ct);
            submitted = true;
        }
        catch (InvalidOperationException)
        {
            // Never record SMTP diagnostics. A failed submission schedules a bounded retry of this same link.
        }
        await invitations.CompleteMailAsync(mail, submitted, ct);
        return submitted;
    }
}
