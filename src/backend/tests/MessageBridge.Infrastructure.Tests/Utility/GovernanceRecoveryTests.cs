using MassTransit;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using MessageBridge.Application.Providers;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Delivery;
using MessageBridge.Infrastructure.Governance;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace MessageBridge.Infrastructure.Tests.Utility;

[Collection("Governance meter")]
public sealed class GovernanceRecoveryTests : GovernanceFixture
{
    [Fact]
    public async Task Abandoned_preparation_requeues_before_expiry_and_keeps_the_encrypted_input()
    {
        using var s = new Scenario(true);
        var c = await SetupAsync(s);
        (await s.SendAsync(c)).ShouldBe("Queued");
        var d = await s.Db.Set<WhatsAppDispatch>().SingleAsync();
        var payload = (await s.Db.Set<ReadyWork>().SingleAsync()).Envelope.ToArray();
        d.State = "Preparing";
        d.PrepareUntil = Now.AddMinutes(-1);
        await s.Db.SaveChangesAsync();
        var version = d.Version;
        using var services = new ServiceCollection().AddSingleton(s.Db).AddSingleton(s.Catalog).AddSingleton(s.Media)
            .BuildServiceProvider();
        using var sweep = new PreparationSweep(services.GetRequiredService<IServiceScopeFactory>(),
            s.Settings, NullLogger<PreparationSweep>.Instance);
        await sweep.SweepAsync(default);
        await sweep.SweepAsync(default);
        d.State.ShouldBe("Queued");
        d.Version.ShouldBe(version + 1);
        (await s.Db.Set<ReadyWork>().AsNoTracking().SingleAsync()).Envelope.ShouldBe(payload);
        (await s.Db.Set<WhatsAppAttempt>().AnyAsync()).ShouldBeFalse();
    }

    [Theory]
    [InlineData("pause", "SenderPaused")]
    [InlineData("defer", "CapacityDeferred")]
    [InlineData("rate", "PricingUnavailable")]
    public async Task Final_cutoff_rechecks_conditions_after_upload_without_consuming_permits(string change, string reason)
    {
        using var s = new Scenario(true, true);
        var c = await SetupAsync(s, attachment: true);
        await s.Catalog.RegisterAsync(App, s.File());
        s.DuringRead = async () =>
        {
            if (change == "pause")
            {
                await RecoveryGate.RecordIncidentAsync(s.Db, s.Settings, new WhatsAppAttempt
                {
                    SenderId = s.Settings.Sender.PhoneNumberId!,
                    Result = "Rejected",
                    ProviderCode = 190
                });
            }
            else if (change == "defer")
            {
                s.Settings.Rules.SenderPerSecond = 0;
            }
            else
            {
                s.Settings.Rules.Rates = [];
            }
        };
        (await s.SendAsync(c)).ShouldBe("Queued");
        var worker = s.Sender((_, _, _) => throw new InvalidOperationException("Unexpected submission"));
        (await worker.RunNextAsync(default)).ShouldBeTrue();
        s.Reads.ShouldBe(1);
        (await s.Db.Set<WhatsAppDispatch>().SingleAsync()).Reason.ShouldBe(reason);
        (await s.Db.Set<ReadyWork>().CountAsync()).ShouldBe(1);
        (await s.Db.Set<Permit>().CountAsync()).ShouldBe(0);
        (await s.Db.Set<WhatsAppAttempt>().CountAsync()).ShouldBe(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Pre_cutover_retry_reauthenticates_the_pinned_request_and_requires_fresh_capacity(bool defer)
    {
        using var s = new Scenario(true, true);
        var c = await SetupAsync(s, amount: null);
        var rules = s.Settings.Rules;
        rules.Enabled = false;
        await s.SendAsync(c, (_, _, _) => Task.FromResult(new WhatsAppReceipt(WhatsAppOutcome.Rejected, ProviderCode: 130429)));
        var attempt = await s.Db.Set<WhatsAppAttempt>().SingleAsync();
        attempt.NextEligibleAt = Now.AddMinutes(-1);
        await s.Db.SaveChangesAsync();
        rules.Enabled = true;
        rules.PreviousDigestVariables = ["missing-" + Guid.NewGuid()];
        if (defer)
        {
            rules.RecipientPerMinute = 0;
        }
        await new Accounts(s.Db, s.Settings).ChangeAsync(App, Budget(), "staff");
        var worker = s.Sender((_, _, _) => Task.FromResult(new WhatsAppReceipt(WhatsAppOutcome.Simulated)));
        await worker.RetryAsync(attempt.DispatchId, default);
        var d = await s.Db.Set<WhatsAppDispatch>().SingleAsync();
        d.State.ShouldBe(defer ? "RetryScheduled" : "Simulated");
        (await s.Db.Set<WhatsAppAttempt>().CountAsync()).ShouldBe(defer ? 1 : 2);
        (await s.Db.Set<Coverage>().CountAsync()).ShouldBe(defer ? 0 : 1);
        (await s.Db.Set<ProtectedWhatsAppPayload>().AnyAsync()).ShouldBe(defer);
    }

    [Fact]
    public async Task Startup_checks_freeze_ledger_drift_and_process_withdrawals_without_a_provider_call()
    {
        using var s = new Scenario(true, true);
        var c = await SetupAsync(s);
        (await s.SendAsync(c)).ShouldBe("Queued");
        await new ContactPolicy(s.Db, s.Settings).UpdateAsync(App, Grant() with { Kind = "Withdraw" });
        (await s.Db.Set<Allocation>().SingleAsync()).Settled = 5;
        await s.Db.SaveChangesAsync();
        var frozen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        s.Db.SavedChanges += (_, _) =>
        {
            if (s.Db.Set<WhatsAppDispatch>().Local.Any(d => d.Reason == "Suppressed"))
            {
                blocked.TrySetResult();
            }
        };
        await RunWorkerAsync(s, ObserveLedger(s, frozen), Task.WhenAll(frozen.Task, blocked.Task));
        (await s.Db.Set<Posting>().CountAsync(p => p.Kind == "Freeze")).ShouldBe(1);
        (await s.Db.Set<WhatsAppAttempt>().AnyAsync()).ShouldBeFalse();
    }

    private static IDbContextFactory<MessageBridgeDbContext> ObserveLedger(Scenario s, TaskCompletionSource frozen)
    {
        var options = (DbContextOptions<MessageBridgeDbContext>)s.Db.GetService<IDbContextOptions>();
        var factory = Substitute.For<IDbContextFactory<MessageBridgeDbContext>>();
        factory.CreateDbContextAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            var db = new MessageBridgeDbContext(options);
            db.SavedChanges += (_, _) =>
            {
                if (db.Set<Allocation>().Local.Any(p => p.Freeze == "LedgerMismatch"))
                {
                    frozen.TrySetResult();
                }
            };
            return Task.FromResult(db);
        });
        return factory;
    }

    private static async Task RunWorkerAsync(Scenario s, IDbContextFactory<MessageBridgeDbContext> factory, Task completed)
    {
        using var services = new ServiceCollection().AddSingleton(s.Sender((_, _, _) =>
            throw new InvalidOperationException("Unexpected submission"))).BuildServiceProvider();
        using var config = new ConfigurationManager { ["Delivery:Retries"] = "true" };
        using var worker = new DeliveryWorker(factory, s.Settings, config, services.GetRequiredService<IServiceScopeFactory>(),
            Substitute.For<IBus>(), NullLogger<DeliveryWorker>.Instance);
        await worker.StartAsync(default);
        try
        {
            await completed.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            await worker.StopAsync(default);
        }
    }
}
