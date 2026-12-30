using System.Text.Json;
using MessageBridge.Admin;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Delivery;
using MessageBridge.Infrastructure.Governance;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.Infrastructure.Reporting;
using MessageBridge.IntegrationTests.Fixtures;
using MessageBridge.IntegrationTests.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace MessageBridge.IntegrationTests;

[Collection(IntegrationTestCollection.Name)]
public sealed class ReportingTests(IntegrationEnvironmentFixture fixture) : GovernanceFixture
{
    [Fact]
    public async Task Manager_summaries_use_scoped_reader_and_expose_only_public_application_and_revision_names()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        await SendAsync(UtilityRouteTests.Link(Retail));
        await DrainAsync();
        await new ReportJob(db, _settings).RefreshAsync(false, default);
        var (_, role) = await fixture.ApplyReportGrantsAsync(db.Database.GetDbConnection().Database);
        await using var reader = new MessageBridgeDbContext(_options);
        await using var tx = await reader.Database.BeginTransactionAsync();
        await reader.Database.ExecuteSqlAsync($"SELECT set_config('role', {role}, true)");
        var reports = new ReportApi(db, _settings, new EphemeralDataProtectionProvider(), reader);
        await CheckSummariesAsync(reports);
        _calls.Count.ShouldBe(1);
    }

    private async Task CheckSummariesAsync(ReportApi reports)
    {
        var context = new DefaultHttpContext();
        context.Items[typeof(OperatorSession)] = new OperatorSession
        {
            Account = new OperatorAccount { Scope = _settings.Scope, Login = "manager", Role = "TemplateManager" }
        };
        foreach (var area in new[] { "overview", "applications", "usage", "exceptions" })
        {
            var query = new SummaryQuery(Retail, null, null, area == "usage" ? "invoice_ready" : null, null, null, null);
            var response = (IValueHttpResult)await reports.SummaryAsync(context, area, query);
            var rows = JsonSerializer.SerializeToElement(response.Value, JsonSerializerOptions.Web).GetProperty("rows");
            rows.GetArrayLength().ShouldBe(area == "exceptions" ? 0 : 1);
            rows.GetRawText().ShouldNotContain("shop-demo");
            rows.GetRawText().ShouldNotContain("usd-market");
            if (area == "usage")
            {
                rows[0].GetProperty("template").GetString().ShouldBe("invoice_ready");
                rows[0].GetProperty("requested").GetInt64().ShouldBe(1);
            }
        }
    }

    [Fact]
    public async Task Reporting_grants_allow_projection_and_read_only_queries()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        var (projector, reader) = await fixture.ApplyReportGrantsAsync(db.Database.GetDbConnection().Database);
        var valid = await db.Database.SqlQuery<bool>($"""
            SELECT has_table_privilege({projector}::name, 'report_row', 'INSERT')
                AND has_table_privilege({projector}::name, 'report_change', 'DELETE')
                AND NOT has_table_privilege({projector}::name, 'spending_ledger', 'UPDATE')
                AND has_table_privilege({reader}::name, 'report_row', 'SELECT')
                AND NOT has_table_privilege({reader}::name, 'report_row', 'UPDATE')
                AND NOT has_table_privilege({reader}::name, 'whatsapp_dispatch', 'SELECT') AS "Value"
            """).SingleAsync();
        valid.ShouldBeTrue();
    }

    [Fact]
    public async Task Incremental_refresh_retains_changes_on_mismatched_processing_owner()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        await SendAsync(UtilityRouteTests.Link(Retail));
        await db.MessageProcessingRecords.ExecuteUpdateAsync(s => s.SetProperty(x => x.TenantId, "different"));
        db.ChangeTracker.Clear();
        var job = new ReportJob(db, _settings);
        var error = await Should.ThrowAsync<InvalidOperationException>(() => job.RefreshAsync(false, default));
        error.Message.ShouldContain("ownership");
        (await db.Set<ChangeNotice>().AnyAsync()).ShouldBeTrue();
        (await db.Set<Checkpoint>().AnyAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task Two_products_keep_original_snapshot_during_late_read_and_rebuild()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db, "0.230");
        await new Accounts(db, _settings).ChangeAsync(Garage, Budget("0.345") with { ExpectedVersion = 1 }, "operator");
        foreach (var app in new[] { Retail, Retail, Garage, Retail })
        {
            await SendAsync(UtilityRouteTests.Link(app));
        }
        await Task.WhenAll(DrainAsync(), DrainAsync());
        _calls.Count.ShouldBe(3);
        var job = new ReportJob(db, _settings);
        await job.RefreshAsync(false, default);
        var rows = db.Set<ReportRow>().AsNoTracking().Where(x => !x.Events);
        (await rows.CountAsync()).ShouldBe(4);
        (await rows.SumAsync(x => x.Blocked)).ShouldBe(1);
        foreach (var a in await db.Set<WhatsAppAttempt>().AsNoTracking().ToListAsync())
        {
            db.Add(new DeliveryItem
            {
                Id = Guid.NewGuid().ToString("N"),
                Scope = _settings.Scope,
                Sender = a.SenderId,
                ProviderId = a.ProviderId,
                Kind = "read",
                Billable = true,
                Received = _now,
                ProviderTime = _now.AddDays(2),
                Due = _now
            });
        }
        await db.SaveChangesAsync();
        await DeliveryProjection.RunAsync(db, _settings, DateTimeOffset.UtcNow, default);
        db.ChangeTracker.Clear();
        await job.RefreshAsync(false, default);
        (await rows.Where(x => x.Generation == 1).SumAsync(x => x.Delivered)).ShouldBe(0);
        await job.RefreshAsync(true, default);
        var current = await rows.Where(x => x.Until == null).ToListAsync();
        current.Sum(x => x.Sent).ShouldBe(3);
        current.Sum(x => x.Read).ShouldBe(3);
        current.Sum(x => x.Delivered).ShouldBe(3);
        current.Where(x => x.Application == Retail).Sum(x => x.Settled).ShouldBe(0.230m);
        current.Where(x => x.Application == Garage).Sum(x => x.Settled).ShouldBe(0.115m);
        _calls.Count.ShouldBe(3);
    }

    [Fact]
    public async Task Attributed_variance_stops_only_one_application_until_clean_and_released()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        var close = new MonthlyClose(db, _settings);
        var month = DateOnly.FromDateTime(_now.AddHours(5.5).Date);
        var input = new Invoice("123", Retail, month.AddDays(1 - month.Day), 1, "INR", "month-1",
            [new ChargeLine("base", 100)], 5, 2, 18, 115);
        await Should.ThrowAsync<CatalogError>(() => close.ImportAsync(input with { Lines = null! }, "alpha", true));
        var preview = await close.ImportAsync(input, "alpha", true);
        preview.Payable.ShouldBe(115);
        (await close.History.CountAsync()).ShouldBe(0);
        await close.ImportAsync(input, "alpha", false);
        await close.ImportAsync(input, "alpha", false);
        var frozen = await close.History.SingleAsync();
        frozen.Frozen.ShouldBeTrue();
        await Should.ThrowAsync<CatalogError>(() => close.ReleaseAsync(frozen.Id, "beta", "premature"));
        await Should.ThrowAsync<CatalogError>(() => close.ImportAsync(input with { Reference = "other" }, "alpha", false));
        await Should.ThrowAsync<CatalogError>(() => close.ImportAsync(input with { Lines = [new("x", 50), new("x", 50)] }, "alpha", false));
        await SendAsync(UtilityRouteTests.Link(Retail));
        await SendAsync(UtilityRouteTests.Link(Garage));
        await DrainAsync();
        _calls.Count.ShouldBe(1);
        (await db.Set<WhatsAppDispatch>().SingleAsync(d => d.ApplicationId == Retail)).Reason.ShouldBe("StatementFrozen");
        var corrected = input with { Lines = [new("base", 0)], Revision = 2, Discount = 0, Adjustment = 0, Tax = 0, Total = 0 };
        await close.ImportAsync(corrected, "beta", false);
        frozen.Frozen.ShouldBeTrue();
        var latest = await close.History.MaxAsync(s => s.Id);
        await close.ReleaseAsync(latest, "beta", "rechecked");
        frozen.ReleasedBy.ShouldBe("beta");
        await Should.ThrowAsync<CatalogError>(() => close.ReleaseAsync(latest, "beta", "repeat"));
        await SendAsync(UtilityRouteTests.Link(Retail));
        await DrainAsync();
        _calls.Count.ShouldBe(2);
    }

    [Fact]
    public async Task A_statement_import_is_saved_even_if_its_caller_leaves_while_it_waits()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        var month = DateOnly.FromDateTime(_now.AddHours(5.5).Date);
        var input = new Invoice("123", Retail, month.AddDays(1 - month.Day), 1, "INR", "month-1",
            [new ChargeLine("base", 100)], 5, 2, 18, 115);
        await using var importer = new MessageBridgeDbContext(_options);
        await importer.Database.OpenConnectionAsync();
        var pid = ((Npgsql.NpgsqlConnection)importer.Database.GetDbConnection()).ProcessID;
        using var caller = new CancellationTokenSource();
        Task import;
        await using (var held = await new TemplateCatalog(db, _settings).LockAsync())
        {
            import = new MonthlyClose(importer, _settings).ImportAsync(input, "importer", false, caller.Token);
            var blocked = db.Database.SqlQuery<bool>($"SELECT pg_backend_pid() = ANY(pg_blocking_pids({pid})) AS \"Value\"");
            await IntegrationEnvironmentFixture.PollUntilAssertedAsync(() => blocked.SingleAsync(),
                "The import did not wait for the catalog transaction.");
            await caller.CancelAsync();
        }
        await import;
        await using var fresh = new MessageBridgeDbContext(_options);
        (await new MonthlyClose(fresh, _settings).History.SingleAsync()).Actor.ShouldBe("importer");
        (await new TemplateCatalog(fresh, _settings).History.CountAsync(a => a.Actor == "importer")).ShouldBe(1);
    }

    [Fact]
    public async Task Populated_upgrade_and_interrupted_rebuild_preserve_prior_rows_and_pending_changes()
    {
        await using var scenario = await MigratedDatabaseScenario.BeforeOperatorAccessAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        await SendAsync(UtilityRouteTests.Link(Retail));
        await DrainAsync();
        await scenario.FinishLegacySeedAsync();
        await db.Database.MigrateAsync("20261219183527_GovernedRecovery");
        await db.Database.MigrateAsync();
        await using (var owner = new MessageBridgeDbContext(_options))
        await using (await owner.Database.BeginTransactionAsync())
        {
            await owner.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({_settings.Scope}, 31))");
            var job = new ReportJob(db, _settings);
            (await job.RefreshAsync(false, default)).ShouldBe(0);
            var error = await Should.ThrowAsync<InvalidOperationException>(() => job.RefreshAsync(true, default));
            error.Message.ShouldContain("busy");
        }
        await new ReportJob(db, _settings).RefreshAsync(false, default);
        await SendAsync(UtilityRouteTests.Link(Garage));
        await DrainAsync();
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE report_row ADD CONSTRAINT inject_failure CHECK ("Generation" = 1)
            """);
        await using (var failed = new MessageBridgeDbContext(_options))
        {
            await Should.ThrowAsync<DbUpdateException>(() => new ReportJob(failed, _settings).RefreshAsync(true, default));
        }
        db.ChangeTracker.Clear();
        (await db.Set<Checkpoint>().SingleAsync()).Generation.ShouldBe(1);
        (await db.Set<ReportRow>().CountAsync(r => r.Until == null && !r.Events)).ShouldBe(1);
        (await db.Set<ChangeNotice>().AnyAsync()).ShouldBeTrue();
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE report_row DROP CONSTRAINT inject_failure");
        await new ReportJob(db, _settings).RefreshAsync(true, default);
        (await db.Set<ReportRow>().CountAsync(r => r.Until == null && !r.Events)).ShouldBe(2);
        (await db.Set<ChangeNotice>().AnyAsync()).ShouldBeFalse();
        _calls.Count.ShouldBe(2);
    }
}
