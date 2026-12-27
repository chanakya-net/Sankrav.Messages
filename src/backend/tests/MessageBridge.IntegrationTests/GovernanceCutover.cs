using Google.Protobuf;
using MessageBridge.Domain.Processing;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Governance;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.IntegrationTests.Fixtures;
using MessageBridge.IntegrationTests.Persistence;
using MessageBridge.Publisher.EntityFrameworkCore.Outbox;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace MessageBridge.IntegrationTests;

[Collection(IntegrationTestCollection.Name)]
public sealed class GovernanceTestsCutover(IntegrationEnvironmentFixture fixture) : GovernanceFixture
{
    [Fact]
    public async Task Populated_cutover_backfills_proven_ownership_and_blocks_ambiguous_rows()
    {
        await using var scenario = await MigratedDatabaseScenario.BeforeOperatorAccessAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        var request = UtilityRouteTests.Link(Retail);
        await SendAsync(request);
        await DrainAsync();
        // The preceding release used a v1 fingerprint. Its schema predates the wrapped identity secret.
        var legacy = request.Clone();
        legacy.RequestedAtUtc = null;
        legacy.ClearCorrelationId();
        var key = System.Text.Encoding.UTF8.GetBytes(_settings.Sender.DigestKey!);
        var fingerprint = System.Security.Cryptography.HMACSHA256.HashData(key, legacy.ToByteArray());
        (await db.MessageProcessingRecords.SingleAsync()).PayloadHash = "v1:" + Convert.ToHexString(fingerprint);
        var unknown = UtilityRouteTests.Link(Retail);
        db.Add(new MessageProcessingRecord
        {
            Id = Guid.NewGuid(),
            MessageType = "SendUtilityCommand",
            MessageId = unknown.MessageId,
            Status = ProcessingStatus.Rejected
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await scenario.FinishLegacySeedAsync();
        await db.Database.MigrateAsync("20261219162153_DeliveryMaintenance");
        await db.Database.MigrateAsync("20261219173627_DispatchGovernance");
        (await db.Database.SqlQueryRaw<int>("""
            SELECT count(*)::int AS "Value" FROM pg_indexes WHERE tablename='message_processing_history'
            AND indexname IN ('ux_compat_global','ux_compat_product')
            """).SingleAsync()).ShouldBe(2);
        await db.Database.MigrateAsync();
        await db.Database.MigrateAsync();
        (await db.MessageProcessingRecords.SingleAsync(r => r.MessageId == request.MessageId)).DispatchScope.ShouldBe(_settings.Scope);
        (await SendAsync(request)).ShouldBe("Accepted");
        (await SendAsync(unknown)).ShouldBe("LegacyQuarantine");
        var other = UtilityRouteTests.Link(Garage);
        other.MessageId = request.MessageId;
        _settings.Rules.Enabled = false;
        (await SendAsync(other)).ShouldBe("LegacyQuarantine");
        _calls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Migration_receipt_never_invents_consent_or_accepts_an_unbound_product()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        _settings.Rules.MigrationApplication = Retail;
        var migration = new LegacyIntake(db, _settings);
        var legacy = new Contracts.V1.SendWhatsAppMessageCommand { TenantId = "shop-demo", MessageId = "legacy" };
        await migration.ReceiveAsync(Retail, legacy);
        await migration.ReceiveAsync(Retail, legacy);
        await Should.ThrowAsync<InvalidDataException>(() => migration.ReceiveAsync(Garage, legacy));
        var receipt = await db.MessageProcessingRecords.SingleAsync();
        receipt.ApplicationId.ShouldBe(Retail);
        receipt.FailureReason.ShouldBe("LegacyEvidenceRequired");
        (await db.Set<WhatsAppAttempt>().CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task Stock_outbox_cutover_preserves_pending_data_and_requires_legacy_resolution()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var sql = scenario.DbContext.Database;
        await sql.ExecuteSqlRawAsync("""
            CREATE TABLE "MessageBridgeOutboxMessages" ("MessageId" text, "PublishedAtUtc" timestamptz, "Payload" bytea);
            CREATE UNIQUE INDEX "IX_MessageBridgeOutboxMessages_MessageId" ON "MessageBridgeOutboxMessages" ("MessageId");
            INSERT INTO "MessageBridgeOutboxMessages" VALUES ('same', NULL, decode('1234','hex'));
            """);
        using var reader = new StreamReader(typeof(GovernanceTestsCutover).Assembly.GetManifestResourceStream("phase4-outbox.sql")!);
        var migration = await reader.ReadToEndAsync();
        var error = await Should.ThrowAsync<Npgsql.PostgresException>(() => sql.ExecuteSqlRawAsync(migration));
        error.SqlState.ShouldBe("P0001");
        (await sql.SqlQueryRaw<string>("""
            SELECT encode("Payload",'hex') AS "Value" FROM "MessageBridgeOutboxMessages" WHERE "PublishedAtUtc" IS NULL
            """).SingleAsync()).ShouldBe("1234");
        await sql.ExecuteSqlRawAsync("""UPDATE "MessageBridgeOutboxMessages" SET "PublishedAtUtc" = now()""");
        await sql.ExecuteSqlRawAsync(migration);
        await sql.ExecuteSqlRawAsync(migration);
        await sql.ExecuteSqlRawAsync("""
            INSERT INTO "MessageBridgeOutboxMessages" ("MessageId", "DispatchScope") VALUES ('same','retail'), ('same','garage')
            """);
        var duplicate = await Should.ThrowAsync<Npgsql.PostgresException>(() => sql.ExecuteSqlRawAsync("""
            INSERT INTO "MessageBridgeOutboxMessages" ("MessageId", "DispatchScope") VALUES ('same','retail')
            """));
        duplicate.SqlState.ShouldBe("23505");
    }

    [Fact]
    public async Task Same_id_outbox_rows_have_distinct_scopes_and_stale_lease_cannot_mark_either()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var factory = new OutboxTestDbContextFactory(scenario.DbContext.Database.GetConnectionString()!);
        await using var db = factory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(db.Database.GenerateCreateScript());
        foreach (var app in new[] { Retail, Garage })
        {
            db.Add(new MessageBridgeOutboxMessage
            {
                Id = app,
                MessageId = "same",
                DispatchScope = app,
                CorrelationId = "correlation",
                ExchangeName = "test",
                Headers = "{}",
                RoutingKey = app,
                Payload = [1],
                CreatedAtUtc = _now.UtcDateTime,
                LeaseId = Guid.NewGuid()
            });
        }
        await db.SaveChangesAsync();
        var stale = await db.Set<MessageBridgeOutboxMessage>().SingleAsync(m => m.Id == Retail);
        await using var peer = factory.CreateDbContext();
        await peer.Set<MessageBridgeOutboxMessage>().Where(x => x.Id == Retail).ExecuteUpdateAsync(u =>
            u.SetProperty(x => x.LeaseId, Guid.NewGuid()));
        stale.PublishedAtUtc = DateTime.UtcNow;
        await Should.ThrowAsync<DbUpdateConcurrencyException>(() => db.SaveChangesAsync());
        (await peer.Set<MessageBridgeOutboxMessage>().CountAsync(x => x.PublishedAtUtc != null)).ShouldBe(0);
    }

    [Fact]
    public async Task Garage_transitions_and_receipt_reprints_use_stable_business_occurrences()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        var visit = UtilityRouteTests.Link(Garage);
        visit.MessageId = visit.TransactionRef = "job-7-revision-1";
        var updated = visit.Clone();
        updated.MessageId = updated.TransactionRef = "job-7-revision-2";
        await SendAsync(visit);
        await SendAsync(visit);
        await SendAsync(updated);
        await DrainAsync();
        (await SendAsync(updated)).ShouldBe("Accepted");
        _calls.Select(c => c.MessageId).Distinct().Count().ShouldBe(2);
        _calls.Count.ShouldBe(2);
        var expired = UtilityRouteTests.Link(Retail);
        expired.ExpiresAtUtc = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(_now.AddDays(-1));
        (await SendAsync(expired)).ShouldBe("RequestExpired");
        await DrainAsync();
        _calls.Count.ShouldBe(2);
    }

    [Fact]
    public async Task Mixed_market_quotes_and_cap_edit_preserve_both_allocations()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db, "1");
        var first = _settings.Rules.Rates[0];
        _settings.Rules.Rates = [first, first with { Prefix = "+91", Version = "other", Ceiling = 0.2m }];
        const string phone = "+919999999999";
        await new ContactPolicy(db, _settings).UpdateAsync(Retail, Grant() with { Recipient = phone, Reference = "other" });
        for (var i = 0; i < 12; i++)
        {
            var command = UtilityRouteTests.Link(Retail);
            if (i % 2 == 0)
            {
                command.PhoneNumber = phone;
                command.ConsentRef = "other";
            }
            await SendAsync(command);
        }
        await SendAsync(UtilityRouteTests.Link(Garage));
        var accounts = new Accounts(db, _settings);
        async Task EditAsync()
        {
            try
            {
                await accounts.ChangeAsync(Retail, Budget("0.95") with { ExpectedVersion = 1 }, "finance");
            }
            catch (CatalogError e) when (e.Status == 409)
            {
                db.ChangeTracker.Clear();
            }
        }
        await Task.WhenAll(DrainAsync(), DrainAsync(), EditAsync());
        db.ChangeTracker.Clear();
        var period = await accounts.Periods(Retail).SingleAsync();
        (await accounts.MatchesAsync(period)).ShouldBeTrue();
        period.Available.ShouldBeGreaterThanOrEqualTo(0);
        (await accounts.Periods(Garage).SingleAsync()).Held.ShouldBe(0.115m);
        var holds = await db.Set<Coverage>().ToListAsync();
        holds.Select(h => h.Amount).Distinct().Count().ShouldBe(2);
        holds.Count.ShouldBe(_calls.Count);
        (await db.Set<Posting>().Where(p => p.Kind == "Hold").MinAsync(p => p.After)).ShouldBeGreaterThanOrEqualTo(0);
    }
}
