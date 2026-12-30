using System.Text.Json;
using MessageBridge.Application.Templates;
using MessageBridge.Infrastructure.Catalog;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace MessageBridge.Infrastructure.Tests.Utility;

public sealed class CatalogTests
{
    private static string Inventory(Revision r, string state = "APPROVED", string category = "UTILITY")
    {
        var template = CatalogFixtures.Observe(r);
        return JsonSerializer.Serialize(new
        {
            data = new[] { new
            {
                name = template.Name,
                id = "12345",
                language = template.Language,
                status = state,
                category,
                parameter_format = template.Format,
                components = template.Components,
                rejected_reason = "INCORRECT_CATEGORY"
            } }
        });
    }

    [Theory]
    [InlineData("timeout", 502)]
    [InlineData("outage", 502)]
    [InlineData("invalid", 502)]
    [InlineData("throttle", 429)]
    [InlineData("""{"error":{"message":"private","code":80008,"is_transient":true}}""", 429)]
    [InlineData("""{"error":{"message":"private","code":100,"error_subcode":4}}""", 422)]
    [InlineData("not-found", 422)]
    [InlineData("""{"error":{"message":"private","code":190}}""", 422)]
    public async Task Inventory_failure_never_impersonates_a_session_failure(string reply, int status)
    {
        using var s = new Scenario();
        s.Responses.Enqueue(reply);
        var error = await Assert.ThrowsAsync<CatalogError>(() => s.Client.SearchAsync("receipt", default));
        error.Status.ShouldBe(status);
        error.Message.ShouldContain("Meta");
        error.Message.ShouldNotContain("private");
    }

    [Theory]
    [InlineData(false, 429, null)]
    [InlineData(true, 429, null)]
    [InlineData(false, 400, 4)]
    [InlineData(false, 400, 80007)]
    [InlineData(false, 400, 80008)]
    [InlineData(true, 403, 80007)]
    [InlineData(false, 503, 80008)]
    [InlineData(false, 200, 4)]
    public async Task Rate_limited_creation_retries_the_same_operation_after_backoff(bool media, int status, int? code)
    {
        using var s = new Scenario();
        var repo = s.Catalog;
        var draft = CatalogFixtures.Receipt;
        var edit = media
            ? new DraftEdit(draft with { Variant = "Attachment" }, Sample: Convert.ToBase64String(s.Pdf), Mime: "application/pdf")
            : new DraftEdit(draft);
        var r = await repo.SaveAsync(edit, "alpha", s.Keys);
        var op = await repo.QueueAsync(r.Id, 1, true, "alpha");
        var earliest = DateTimeOffset.UtcNow.AddMinutes(10);
        s.RetryAfter = media ? new(earliest.AddSeconds(1)) : new(TimeSpan.FromMinutes(10));
        s.NextStatus = (System.Net.HttpStatusCode)status;
        s.Responses.Enqueue(code == null ? "throttle" : JsonSerializer.Serialize(new { error = new { code, message = "private" } }));
        await repo.ProcessAsync(s.Client, default);
        s.Db.ChangeTracker.Clear();
        var waiting = await repo.Operations.SingleAsync();
        waiting.State.ShouldBe("RateLimited");
        waiting.Error.ShouldNotBeNull();
        waiting.Error.ShouldContain($"HTTP {status}");
        waiting.Error.ShouldNotContain("private");
        if (code != null)
        {
            waiting.Error.ShouldContain($"code {code}");
        }
        (await repo.FindAsync(r.Id)).Status.ShouldBe("Submitting");
        (await repo.History.AnyAsync(x => x.Action == "Rejected")).ShouldBeFalse();
        waiting.Due.ShouldBeGreaterThanOrEqualTo(earliest);
        (await repo.QueueAsync(r.Id, 1, true, "beta")).Id.ShouldBe(op.Id);
        (await repo.QueueAsync(r.Id, 2, false, "beta")).Id.ShouldBe(op.Id);
        (await repo.ProcessAsync(s.Client, default)).ShouldBeFalse();
        s.Requests.Count.ShouldBe(1);
        waiting.Due = DateTimeOffset.UtcNow.AddSeconds(-1);
        await s.Db.SaveChangesAsync();
        if (media)
        {
            s.Responses.Enqueue("""{"id":"upload:session"}""");
            s.Responses.Enqueue("""{"h":"sample"}""");
        }
        s.Responses.Enqueue("""{"id":"12345"}""");
        await repo.ProcessAsync(s.Client, default);
        var done = await repo.Operations.SingleAsync();
        done.Id.ShouldBe(op.Id);
        done.State.ShouldBe("Done");
        done.Error.ShouldBeNull();
        (await repo.FindAsync(r.Id)).Status.ShouldBe("Pending");
        (await repo.FindAsync(r.Id)).Sample.ShouldBeNull();
        s.Requests.Last().ShouldContain(r.ProviderName);
        if (!media)
        {
            s.Requests.Last().ShouldBe(s.Requests.First());
        }
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("expired-lease")]
    [InlineData("stopped")]
    public async Task Repeated_throttling_never_replays_a_lost_or_stopped_attempt(string outcome)
    {
        using var s = new Scenario();
        var repo = s.Catalog;
        var r = await repo.SaveAsync(new(CatalogFixtures.Receipt), "alpha", s.Keys);
        await repo.QueueAsync(r.Id, 1, true, "alpha");
        foreach (var minutes in new[] { 2, 4 })
        {
            var start = DateTimeOffset.UtcNow;
            s.Responses.Enqueue("throttle");
            await repo.ProcessAsync(s.Client, default);
            var waiting = await repo.Operations.SingleAsync();
            waiting.Due.ShouldBeGreaterThanOrEqualTo(start.AddMinutes(minutes));
            waiting.State.ShouldBe("RateLimited");
            waiting.Due = start.AddSeconds(-1);
            await s.Db.SaveChangesAsync();
        }
        if (outcome == "stopped")
        {
            await repo.StopAsync(r.Id, 2, "alpha", "stop", false);
            await repo.ProcessAsync(s.Client, default);
            (await repo.Operations.SingleAsync()).State.ShouldBe("Stopped");
            s.Requests.Count.ShouldBe(2);
            return;
        }
        if (outcome == "timeout")
        {
            s.Responses.Enqueue("timeout");
            await repo.ProcessAsync(s.Client, default);
            var uncertain = await repo.Operations.SingleAsync();
            uncertain.State.ShouldBe("Uncertain");
            uncertain.Due = DateTimeOffset.UtcNow.AddSeconds(-1);
        }
        else
        {
            (await repo.Operations.SingleAsync()).State = "Running";
        }
        await s.Db.SaveChangesAsync();
        s.Db.ChangeTracker.Clear();
        s.Responses.Enqueue(Inventory(r));
        await repo.ProcessAsync(s.Client, default);
        s.Requests.Last().ShouldNotContain("components");
        (await repo.FindAsync(r.Id)).Status.ShouldBe("Approved");
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("outage")]
    [InlineData("""{"id":null}""")]
    [InlineData("""{"error":{"is_transient":true}}""")]
    public async Task Ambiguous_creation_and_failed_lookup_never_authorize_another_create(string reply)
    {
        using var s = new Scenario();
        var repo = s.Catalog;
        var r = await repo.SaveAsync(new(CatalogFixtures.Receipt), "alpha", s.Keys);
        await repo.QueueAsync(r.Id, 1, true, "alpha");
        s.Responses.Enqueue(reply);
        await repo.ProcessAsync(s.Client, default);
        var op = await repo.Operations.SingleAsync();
        op.State.ShouldBe("Uncertain");
        op.Due = DateTimeOffset.UtcNow.AddMinutes(-1);
        await s.Db.SaveChangesAsync();
        foreach (var failure in new[] { "throttle", """{"error":{"code":80007}}""", """{"error":{"code":100}}""" })
        {
            s.Responses.Enqueue(failure);
            await repo.ProcessAsync(s.Client, default);
            var lookup = await repo.Operations.SingleAsync();
            lookup.State.ShouldBe("Uncertain");
            lookup.Due = DateTimeOffset.UtcNow.AddMinutes(-1);
            await s.Db.SaveChangesAsync();
        }
        (await repo.Operations.SingleAsync()).State.ShouldBe("Uncertain");
        (await repo.FindAsync(r.Id)).Status.ShouldBe("Submitting");
        s.Requests.Count(x => x.Contains("components", StringComparison.Ordinal)).ShouldBe(1);
    }

    [Fact]
    public async Task Sample_setup_failure_is_actionable_without_an_inventory_lookup()
    {
        using var s = new Scenario();
        var d = CatalogFixtures.Receipt with { Variant = "Attachment" };
        var edit = new DraftEdit(d, Sample: Convert.ToBase64String(s.Pdf), Mime: "application/pdf");
        var r = await s.Catalog.SaveAsync(edit, "alpha", s.Keys);
        await s.Catalog.QueueAsync(r.Id, 1, true, "alpha");
        s.Settings.MetaAppId = "";
        await s.Catalog.ProcessAsync(s.Client, default);
        var result = await s.Catalog.FindAsync(r.Id);
        result.Status.ShouldBe("Rejected");
        result.Reason!.ShouldContain("Sample");
        result.Sample.ShouldBeNull();
        s.Requests.ShouldBeEmpty();
        (await s.Catalog.ProcessAsync(s.Client, default)).ShouldBeFalse();
    }

    [Fact]
    public async Task Existing_product_accepts_additional_shops_and_keeps_its_grants_and_prefixes()
    {
        using var s = new Scenario(true);
        var d = CatalogFixtures.Receipt;
        var r = await s.SetupAsync(d);
        var repo = s.Catalog;
        s.Binding.Tenants = ["shop-new", "shop-demo", "shop-new"];
        s.Binding.Prefixes = ["https://other.example.org/"];
        await Assert.ThrowsAsync<InvalidOperationException>(() => repo.ProvisionProductAsync("retail"));
        s.Binding.Prefixes = ["https://retail.example.com/invoices/"];
        await repo.ProvisionProductAsync("retail");
        await repo.ProvisionProductAsync("retail");
        s.Db.ChangeTracker.Clear();
        (await repo.History.CountAsync(a => a.Action == "Product tenants added")).ShouldBe(1);
        (await repo.Grants.SingleAsync()).Current.ShouldBe(r.Id);
        (await repo.Products.SingleAsync(p => p.ApplicationId == "garage")).Tenants.ShouldBe(["shop-demo"]);
        foreach (var tenant in new[] { "shop-demo", "shop-new", "unknown" })
        {
            var command = Scenario.Request(d);
            command.TenantId = tenant;
            (await s.SendAsync(command)).ShouldBe(tenant == "unknown" ? "DocumentDenied" : "Simulated");
        }
        var product = await repo.Products.SingleAsync(p => p.ApplicationId == "retail");
        product.Tenants.ShouldBe(["shop-demo", "shop-new"]);
        product.Enabled = false;
        await s.Db.SaveChangesAsync();
        s.Binding.Tenants = ["shop-demo", "shop-new", "shop-third"];
        await Assert.ThrowsAsync<InvalidOperationException>(() => repo.ProvisionProductAsync("retail"));
    }

    [Fact]
    public async Task Meta_test_provisioning_is_scoped_idempotent_and_creates_no_grants()
    {
        using var s = new Scenario();
        var repo = s.Catalog;
        await Assert.ThrowsAsync<CatalogError>(() => CatalogFixtures.SeedAsync(s.Db, s.Settings));
        await Assert.ThrowsAsync<ArgumentException>(() => repo.ProvisionProductAsync("garage"));
        await Assert.ThrowsAsync<ArgumentException>(() => repo.ProvisionProductAsync("retail"));
        s.Binding.Tenants = ["bad tenant"];
        await Assert.ThrowsAsync<ArgumentException>(() => repo.ProvisionProductAsync("retail"));
        s.Binding.Tenants = ["shop-1", "shop-2"];
        s.Binding.Prefixes = ["http://example.org/"];
        await Assert.ThrowsAsync<ArgumentException>(() => repo.ProvisionProductAsync("retail"));
        s.Binding.Prefixes = ["https://retail.example.org/view/"];
        await repo.ProvisionProductAsync("retail");
        await repo.ProvisionProductAsync("retail");
        s.Settings.Bindings["garage"] = new Binding { Tenants = ["shop-3"] };
        await repo.ProvisionProductAsync("garage");
        (await repo.Products.CountAsync()).ShouldBe(2);
        (await repo.History.CountAsync()).ShouldBe(2);
        (await repo.Products.SingleAsync(x => x.ApplicationId == "retail")).Prefixes.ShouldBe(s.Binding.Prefixes);
        (await repo.Grants.AnyAsync()).ShouldBeFalse();
        (await repo.Revisions.AnyAsync()).ShouldBeFalse();
        s.Binding.Tenants = ["other"];
        await Assert.ThrowsAsync<InvalidOperationException>(() => repo.ProvisionProductAsync("retail"));
        s.Settings.Environment = "other";
        (await repo.Products.AnyAsync()).ShouldBeFalse();
        s.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task Refused_create_is_terminal_redacted_and_correctable_in_a_successor()
    {
        using var s = new Scenario();
        var repo = s.Catalog;
        var d = CatalogFixtures.Receipt;
        var r = await repo.SaveAsync(new(d), "alpha", s.Keys);
        var op = await repo.QueueAsync(r.Id, 1, true, "alpha");
        s.Responses.Enqueue("""{"error":{"message":"private sample","code":100,"error_subcode":2388008}}""");
        await repo.ProcessAsync(s.Client, default);
        var target = await repo.FindAsync(r.Id);
        target.Status.ShouldBe("Rejected");
        target.Reason!.ShouldContain("100");
        target.Reason!.ShouldContain("2388008");
        target.Reason!.ShouldNotContain("private");
        target.Eligible(DateTimeOffset.UtcNow, 60).ShouldBeFalse();
        var done = await repo.Operations.SingleAsync();
        done.State.ShouldBe("Done");
        done.Error.ShouldBe(target.Reason);
        (await repo.History.SingleAsync(x => x.Action == "Rejected")).Reason.ShouldBe(target.Reason);
        (await repo.QueueAsync(r.Id, 1, true, "alpha")).Id.ShouldBe(op.Id);
        await Assert.ThrowsAsync<CatalogError>(() => repo.QueueAsync(r.Id, target.Version, false, "alpha"));
        await repo.ScheduleAsync();
        (await repo.ProcessAsync(s.Client, default)).ShouldBeFalse();
        s.Requests.Count.ShouldBe(1);
        var next = await repo.SaveAsync(new(d with { Footer = "Corrected" }), "alpha", s.Keys, d.Key);
        next.Number.ShouldBe(2);
        (await repo.QueueAsync(next.Id, 1, true, "alpha")).Id.ShouldNotBe(op.Id);
    }

    [Fact]
    public async Task Lost_creation_is_reconciled_with_one_post_and_no_grants()
    {
        using var s = new Scenario();
        var repo = s.Catalog;
        var d = CatalogFixtures.Receipt;
        var r = await repo.SaveAsync(new(d), "alpha", s.Keys);
        var op = await repo.QueueAsync(r.Id, 1, true, "alpha");
        (await repo.QueueAsync(r.Id, 1, true, "beta")).Id.ShouldBe(op.Id);
        s.Responses.Enqueue("timeout");
        (await repo.ProcessAsync(s.Client, default)).ShouldBeTrue();
        (await repo.Operations.SingleAsync()).State.ShouldBe("Uncertain");
        (await repo.QueueAsync(r.Id, 2, false, "beta")).Id.ShouldBe(op.Id);
        (await repo.ProcessAsync(s.Client, default)).ShouldBeFalse();
        (await repo.Operations.SingleAsync()).Due = DateTimeOffset.UtcNow.AddMinutes(-1);
        await s.Db.SaveChangesAsync();
        s.Responses.Enqueue(Inventory(r));
        await repo.ProcessAsync(s.Client, default);
        (await repo.FindAsync(r.Id)).Status.ShouldBe("Approved");
        (await repo.Grants.AnyAsync()).ShouldBeFalse();
        s.Requests.Count.ShouldBe(2);
        s.Requests[0].ShouldContain("body_text_named_params");
        s.Requests[1].ShouldNotContain("components");
        s.Responses.Enqueue(Inventory(r));
        var record = (await s.Client.SearchAsync(r.ProviderName, default)).Single();
        (await repo.ImportAsync(d, record, "beta")).Id.ShouldBe(r.Id);
        (await repo.Revisions.CountAsync()).ShouldBe(1);
    }

    [Theory]
    [InlineData("REJECTED", "UTILITY", "Rejected")]
    [InlineData("PAUSED", "UTILITY", "Paused")]
    [InlineData("DISABLED", "UTILITY", "Disabled")]
    [InlineData("APPROVED", "MARKETING", "Reclassified")]
    [InlineData("UNKNOWN", "UTILITY", "Unavailable")]
    [InlineData("PENDING", "UTILITY", "Pending")]
    public async Task Refresh_enforces_category_and_backoff(string status, string category, string expected)
    {
        using var s = new Scenario();
        var r = await s.SetupAsync(CatalogFixtures.Receipt);
        var repo = s.Catalog;
        await repo.QueueAsync(r.Id, 1, false, "alpha");
        s.Responses.Enqueue(Inventory(r, status, category));
        await repo.ProcessAsync(s.Client, default);
        var target = await repo.FindAsync(r.Id);
        target.Status.ShouldBe(expected);
        (await repo.ManifestAsync("retail")).ShouldBeEmpty();
        var error = await Assert.ThrowsAsync<CatalogError>(() => repo.QueueAsync(r.Id, target.Version, false, "beta"));
        error.Status.ShouldBe(429);
        target.NextSync = target.Observed = DateTimeOffset.UtcNow.AddHours(-2);
        await s.Db.SaveChangesAsync();
        await repo.ScheduleAsync();
        s.Responses.Enqueue("throttle");
        await repo.ProcessAsync(s.Client, default);
        (await repo.FindAsync(r.Id)).Observed.ShouldBe(target.Observed);
    }

    [Fact]
    public async Task Scheduled_successor_rechecks_freshness_and_withdrawal_is_independent()
    {
        using var s = new Scenario(true);
        var r = await s.SetupAsync(CatalogFixtures.Receipt);
        var repo = s.Catalog;
        await repo.PublishAsync("garage", r.Key, r.Locale, Scenario.Change(r), "beta");
        var d = r.Draft with { Footer = "Thank you" };
        var successor = await repo.SaveAsync(new(d), "alpha", s.Keys, d.Key);
        await repo.QueueAsync(successor.Id, 1, true, "alpha");
        await repo.ProcessAsync(s.Client, default);
        var schedule = Scenario.Change(successor, 1) with { Effective = DateTimeOffset.UtcNow.AddHours(1) };
        var g = await repo.PublishAsync("garage", r.Key, r.Locale, schedule, "beta");
        g.Current.ShouldBe(r.Id);
        g.Effective = DateTimeOffset.UtcNow.AddSeconds(-1);
        (await repo.FindAsync(successor.Id)).Observed = DateTimeOffset.UtcNow.AddHours(-2);
        await s.Db.SaveChangesAsync();
        await repo.ActivateAsync();
        g.ScheduleStatus.ShouldBe("Blocked at activation");
        g.Current.ShouldBe(r.Id);
        (await repo.FindAsync(successor.Id)).Observed = DateTimeOffset.UtcNow.AddSeconds(-1);
        await s.Db.SaveChangesAsync();
        await repo.PublishAsync("garage", r.Key, r.Locale, schedule with { Version = g.Version }, "beta");
        g.Effective = DateTimeOffset.UtcNow.AddSeconds(-1);
        await s.Db.SaveChangesAsync();
        await repo.ActivateAsync();
        g.Current.ShouldBe(successor.Id);
        await repo.PublishAsync("garage", r.Key, r.Locale, Scenario.Change(r, g.Version), "alpha");
        g.Current.ShouldBe(r.Id);
        await repo.PublishAsync("garage", r.Key, r.Locale, Scenario.Change(r, g.Version, "Withdraw"), "alpha");
        (await repo.ManifestAsync("garage")).ShouldBeEmpty();
        (await repo.ManifestAsync("retail")).Length.ShouldBe(1);
        (await repo.ManifestAsync("unknown")).ShouldBeEmpty();
        (await repo.History.AnyAsync(a => a.Actor == "beta" && a.Action == "Activated")).ShouldBeTrue();
        var command = Scenario.Request(d);
        (await s.SendAsync(command)).ShouldBe("Simulated");
    }

    [Fact]
    public async Task A_stale_edit_is_reported_before_an_unreadable_sample()
    {
        using var s = new Scenario();
        var edit = new DraftEdit(CatalogFixtures.Receipt with { Variant = "Attachment" });
        var r = await s.Catalog.SaveAsync(edit, "alpha", s.Keys);
        foreach (var bad in new[]
        {
            edit with { Mime = "application/pdf", Sample = "not base64!" },
            edit with { Mime = "image/png", Sample = Convert.ToBase64String(s.Pdf) }
        })
        {
            var stale = await Should.ThrowAsync<CatalogError>(() =>
                s.Catalog.SaveAsync(bad with { Version = 9 }, "beta", s.Keys, id: r.Id));
            stale.Status.ShouldBe(409);
            var current = bad with { Version = 1 };
            if (bad.Mime == "image/png")
            {
                (await Should.ThrowAsync<CatalogError>(() => s.Catalog.SaveAsync(current, "beta", s.Keys, id: r.Id)))
                    .Message.ShouldBe("Invalid synthetic media type, content or size");
            }
            else
            {
                await Should.ThrowAsync<FormatException>(() => s.Catalog.SaveAsync(current, "beta", s.Keys, id: r.Id));
            }
        }
    }

    [Fact]
    public async Task Draft_validation_sample_staging_and_submission()
    {
        using var s = new Scenario();
        var repo = s.Catalog;
        var d = CatalogFixtures.Receipt with { Variant = "Attachment" };
        var edit = new DraftEdit(d);
        var r = await repo.SaveAsync(edit, "alpha", s.Keys);
        await Assert.ThrowsAsync<CatalogError>(() => repo.SaveAsync(edit, "beta", s.Keys));
        await Assert.ThrowsAsync<CatalogError>(() => repo.SaveAsync(edit, "beta", s.Keys, id: r.Id));
        await Assert.ThrowsAsync<CatalogError>(() => repo.QueueAsync(r.Id, 1, true, "alpha"));
        edit = edit with { Version = 1, Mime = "application/pdf", Sample = Convert.ToBase64String(s.Pdf) };
        var bad = edit with { Mime = "image/png" };
        await Assert.ThrowsAsync<CatalogError>(() => repo.SaveAsync(bad, "beta", s.Keys, id: r.Id));
        var updated = await repo.SaveAsync(edit, "beta", s.Keys, id: r.Id);
        updated.Sample.ShouldNotBe(s.Pdf);
        await repo.QueueAsync(r.Id, 2, true, "alpha");
        s.Responses.Enqueue("""{"id":"upload:ABC"}""");
        s.Responses.Enqueue("""{"h":"test-handle"}""");
        s.Responses.Enqueue("""{"id":"12345"}""");
        await repo.ProcessAsync(s.Client, default);
        var pending = await repo.FindAsync(r.Id);
        pending.Sample.ShouldBeNull();
        pending.Status.ShouldBe("Pending");
        s.Requests.Count.ShouldBe(3);
        s.Requests[2].ShouldContain("test-handle");
        s.Requests[2].ShouldNotContain("PDF-");
        await Assert.ThrowsAsync<CatalogError>(() => repo.StopAsync(r.Id, 3, "alpha", "https://unsafe", false));
    }

    [Fact]
    public async Task Scoped_registration_is_immutable_and_quarantine_is_final()
    {
        using var s = new Scenario();
        await s.SetupAsync(CatalogFixtures.Receipt);
        var f = s.File();
        var repo = s.Catalog;
        await repo.RegisterAsync("retail", f);
        await repo.RegisterAsync("retail", f);
        await Assert.ThrowsAsync<CatalogError>(() => repo.RegisterAsync("retail", f with { ETag = "other" }));
        await Assert.ThrowsAsync<CatalogError>(() => repo.RegisterAsync("retail", f with { Mime = "application/exe" }));
        await Assert.ThrowsAsync<CatalogError>(() => repo.RegisterAsync("retail", f with { Tenant = "other" }));
        await repo.RegisterAsync("retail", f with { Clean = false });
        await Assert.ThrowsAsync<CatalogError>(() => repo.RegisterAsync("retail", f));
    }
}
