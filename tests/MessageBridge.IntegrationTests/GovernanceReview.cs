using System.Security.Cryptography;
using MessageBridge.Application.Templates;
using MessageBridge.Contracts.V2;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Delivery;
using MessageBridge.Infrastructure.Governance;
using MessageBridge.Infrastructure.Identity;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.IntegrationTests.Fixtures;
using MessageBridge.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace MessageBridge.IntegrationTests;

[Collection(IntegrationTestCollection.Name)]
public sealed class GovernanceTestsReview(IntegrationEnvironmentFixture fixture) : GovernanceFixture
{
    [Fact]
    public async Task Retiring_the_wrapping_key_preserves_dormant_stops_queued_work_and_duplicate_identity()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        var contacts = new ContactPolicy(db, _settings);
        var first = UtilityRouteTests.Link(Retail);
        await SendAsync(first);
        var withdraw = Grant() with { Kind = "Withdraw", Recipient = "+12025550199" };
        await contacts.UpdateAsync(Garage, withdraw);
        var previous = _variable + "_previous";
        Environment.SetEnvironmentVariable(previous, _settings.Sender.DigestKey);
        try
        {
            _settings.Rules.PreviousDigestVariables = [previous];
            Environment.SetEnvironmentVariable(_variable + "_digest", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
            var identity = await db.Set<IdentitySecret>().SingleAsync();
            var version = identity.Version;
            var pending = db.Add(new AuditEntry { Scope = _settings.Scope, Actor = "operator", Action = "Pending" });
            await IdentitySecret.LoadAsync(db, _settings);
            pending.State.ShouldBe(EntityState.Added);
            identity.Version.ShouldBe(version);
            db.ChangeTracker.Clear();
            await contacts.RotateAsync("operator");
            (await db.Set<IdentitySecret>().SingleAsync()).Version.ShouldNotBe(version);
            (await db.Set<AuditEntry>().SingleAsync(x => x.Action == "Identity key rotated")).Actor.ShouldBe("operator");
        }
        finally
        {
            _settings.Rules.PreviousDigestVariables = [];
            Environment.SetEnvironmentVariable(previous, null);
        }
        db.ChangeTracker.Clear();
        await contacts.UpdateAsync(Garage, withdraw);
        (await SendAsync(first)).ShouldBe("Queued");
        var second = UtilityRouteTests.Link(Garage);
        second.PhoneNumber = withdraw.Recipient;
        await SendAsync(second);
        await DrainAsync();
        (await SendAsync(first)).ShouldBe("Accepted");
        (await db.Set<WhatsAppDispatch>().CountAsync(x => x.Reason == "Suppressed")).ShouldBe(1);
        _calls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Mixed_contact_and_delivery_batch_keeps_both_inbox_facts_and_cancellations_match_purpose()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        var command = UtilityRouteTests.Link(Retail);
        await SendAsync(command);
        await DrainAsync();
        await new ContactPolicy(db, _settings).UpdateAsync(Retail, Grant() with
        {
            Kind = "Cancel",
            Purpose = "payment_due",
            Reference = command.TransactionRef
        });
        (await db.Set<ContactFact>().SingleAsync(f => f.Kind == "Cancel")).Late.ShouldBeFalse();
        var value = new
        {
            metadata = new { phone_number_id = "456" },
            messages = new[] { new { from = "12025550123", id = "opt-out", text = new { body = "STOP" } } },
            statuses = new[] { new { id = "delivery", status = "sent", timestamp = "1800000000" } }
        };
        var entry = new { id = "123", changes = new[] { new { field = "messages", value } } };
        var root = System.Text.Json.JsonSerializer.SerializeToElement(
            new { @object = "whatsapp_business_account", entry = new[] { entry } });
        var batch = CallbackBatch.Parse(root, _settings, _now);
        await CallbackBatch.StoreVerifiedAsync(db, _settings, root, batch, default);
        (await db.Set<DeliveryItem>().CountAsync()).ShouldBe(2);
        (await db.Set<ContactFact>().SingleAsync(f => f.Kind == "Withdraw")).Reference.Length.ShouldBe(64);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("business_name")]
    [InlineData("header.1")]
    public async Task Merchant_binding_uses_configured_component_and_denies_a_spoofed_name(string parameter)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        var request = UtilityRouteTests.Link(Retail);
        _settings.Rules.MerchantParameters[request.TemplateId] = parameter;
        request.BodyParameters.Clear();
        var fields = parameter.StartsWith("header.", StringComparison.Ordinal) ? request.HeaderParameters : request.BodyParameters;
        fields.Add(new ComponentValue { Name = parameter.Split('.').Last(), Value = "Demo Store" });
        Worker(db).MerchantMatches(request).ShouldBeTrue();
        fields[0].Value = "Other Store";
        Worker(db).MerchantMatches(request).ShouldBeFalse();
    }

    [Fact]
    public async Task Operator_commit_lock_is_independent_of_dispatch_and_serializes_other_identity_work()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        await using var peer = new MessageBridgeDbContext(_options);
        peer.Database.SetCommandTimeout(3);
        await using var held = await IdentityLock.BeginAsync(db, _settings.Scope, default);
        await using var catalog = await new TemplateCatalog(peer, _settings).LockAsync();
        var acquired = await peer.Database.SqlQuery<bool>(
            $"SELECT pg_try_advisory_xact_lock(hashtextextended({_settings.Scope}, 10)) AS \"Value\"").SingleAsync();
        acquired.ShouldBeFalse();
    }

    [Fact]
    public async Task Budget_and_projection_run_during_catalog_lock_and_aged_recipient_permits_are_cleaned()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        _settings.Rules.RecipientPerMinute = 0;
        await SendAsync(UtilityRouteTests.Link(Retail));
        await DrainAsync();
        await using var peer = new MessageBridgeDbContext(_options);
        peer.Database.SetCommandTimeout(3);
        await using (var tx = await new TemplateCatalog(db, _settings).LockAsync())
        {
            await new Accounts(peer, _settings).SummaryAsync(Garage);
            await DeliveryProjection.RunAsync(peer, _settings, await peer.NowAsync(), default);
        }
        var projection = await db.Set<DeliveryEvent>().SingleAsync();
        var status = System.Text.Json.JsonSerializer.Deserialize<Contracts.V1.WhatsAppDeliveryStatusV1>(projection.Payload);
        status!.NextEligibleAt.ShouldBe((await db.Set<ReadyWork>().SingleAsync()).Due);
        db.Add(new Permit { Scope = _settings.Scope, Bucket = "recipient:expired", Count = 1, Window = 1 });
        await db.SaveChangesAsync();
        await ProcessingHistoryCleanupService.CleanupDeliveryAsync(db, 100, default);
        (await db.Set<Permit>().AnyAsync()).ShouldBeFalse();
        await DispatchMetrics.SampleAsync(db, _settings, await db.NowAsync(), default);
    }

    [Fact]
    public async Task Ingress_accepts_only_current_or_explicitly_overlapping_envelope_keys()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        await SetupAsync(scenario.DbContext);
        var request = UtilityRouteTests.Link(Retail);
        var binding = _settings.Bindings[Retail];
        var previous = _variable + "_old";
        var secret = Environment.GetEnvironmentVariable(_variable)!;
        Environment.SetEnvironmentVariable(previous, secret);
        try
        {
            await SendAsync(request);
            var route = _settings.Environment + ":" + UtilityWire.Route(Retail);
            var job = new UtilityJob(Retail, route, UtilityWire.Seal(request, route, secret).Payload);
            Environment.SetEnvironmentVariable(_variable, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
            binding.KeyVersion = 2;
            binding.PreviousKeyVariables.Add(1, previous);
            (await Worker(scenario.DbContext).DeliverAsync(job, default)).ShouldBe("Queued");
            await DrainAsync();
            binding.PreviousKeyVariables.Clear();
            await Should.ThrowAsync<CryptographicException>(() => Worker(scenario.DbContext).DeliverAsync(job, default));
            _calls.Count.ShouldBe(1);
        }
        finally
        {
            Environment.SetEnvironmentVariable(previous, null);
        }
    }

    [Fact]
    public async Task Pausing_a_credited_month_never_changes_renewal_without_explicit_scope()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        var accounts = new Accounts(db, _settings);
        await accounts.ChangeAsync(Retail, Budget("25") with { Kind = "Credit", ExpectedVersion = 1 }, "finance");
        var edit = Budget("125") with { ExpectedVersion = 2, Paused = true, Monthly = false };
        var paused = await accounts.ChangeAsync(Retail, edit, "finance");
        paused.Renewal.ShouldBe(100m);
        paused.Limit.ShouldBe(125m);
        var future = Budget("110") with { ExpectedVersion = 3, RenewalScope = "CurrentAndFuture" };
        await accounts.ChangeAsync(Retail, future, "finance");
        (await accounts.ReadAsync(Retail, paused.End))!.Limit.ShouldBe(110m);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-2)]
    [InlineData(2)]
    public async Task Corrections_link_to_original_evidence_and_verification_finds_missing_attempt_coverage(int months)
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        await SendAsync(UtilityRouteTests.Link(Retail));
        await DrainAsync();
        var accounts = new Accounts(db, _settings);
        var period = await accounts.Periods(Retail).SingleAsync();
        var prior = await db.Set<Posting>().SingleAsync(p => p.Kind == "Hold");
        var change = Budget("1") with
        {
            Kind = "Charge",
            ExpectedVersion = period.Version,
            Evidence = "receipt-12",
            OriginalEntry = prior.Id,
            DispatchId = prior.DispatchId,
            Attempt = prior.Attempt
        };
        await Should.ThrowAsync<CatalogError>(() => accounts.ChangeAsync(Retail, change with { Attempt = 2 }, "finance"));
        await accounts.ChangeAsync(Retail, change, "finance");
        var adjustment = await db.Set<Posting>().SingleAsync(p => p.Kind == "Charge");
        adjustment.Evidence.ShouldBe(change.Evidence);
        adjustment.DispatchId.ShouldBe(prior.DispatchId);
        adjustment.OriginalEntry.ShouldBe(prior.Id);
        (await accounts.MatchesAsync(period)).ShouldBeTrue();
        var attempt = await db.Set<WhatsAppAttempt>().SingleAsync();
        db.Add(new WhatsAppAttempt
        {
            DispatchId = attempt.DispatchId,
            Number = 2,
            StartedAt = attempt.StartedAt.AddMonths(months),
            SenderId = attempt.SenderId,
            CallbackReference = Guid.NewGuid(),
            LeaseUntil = attempt.LeaseUntil
        });
        period.Freeze = "Deficit";
        await db.SaveChangesAsync();
        await accounts.VerifyAsync();
        period.Freeze.ShouldBe("LedgerMismatch");
        await accounts.ChangeAsync(Retail, Budget("150") with { Kind = "Charge", ExpectedVersion = period.Version }, "finance");
        period.Freeze.ShouldBe("LedgerMismatch");
        await accounts.VerifyAsync();
        (await db.Set<Posting>().CountAsync(x => x.Kind == "Freeze")).ShouldBe(1);
    }
}
