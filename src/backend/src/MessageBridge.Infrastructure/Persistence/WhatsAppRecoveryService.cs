using MessageBridge.Infrastructure.Providers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace MessageBridge.Infrastructure.Persistence;

internal sealed class WhatsAppRecoveryService(
    IDbContextFactory<MessageBridgeDbContext> factory,
    IOptions<MessageProcessingHistoryOptions> history,
    IOptions<WhatsAppOptions> whatsApp) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Keep expiry and lease recovery active whenever WhatsApp is enabled.
        if (!history.Value.RecoveryEnabled && whatsApp.Value.Mode == WhatsAppMode.Disabled)
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try
            {
                await using var db = await factory.CreateDbContextAsync(stoppingToken);
                var now = DateTimeOffset.UtcNow;
                var expired = await db.Set<WhatsAppAttempt>()
                    .Where(a => a.Result == "Submitting" && a.LeaseUntil <= now)
                    .Select(a => a.DispatchId).Take(500).ToListAsync(stoppingToken);
                foreach (var id in expired)
                {
                    await DurableWhatsAppSender.HoldAsync(db, id, "WhatsApp.Interrupted", stoppingToken);
                }

                await db.Set<ProtectedWhatsAppPayload>().Where(p => p.ExpiresAt <= now).ExecuteDeleteAsync(stoppingToken);
            }
            catch (Exception error) when (error is Npgsql.NpgsqlException or DbUpdateException or TimeoutException or IOException)
            {
                // Durable leases remain due for the next pass.
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
