using System.Diagnostics;
using System.Text.Json;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Governance;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.Infrastructure.Providers;
using MessageBridge.Infrastructure.Reporting;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace MessageBridge.Infrastructure.Tests.Utility;

public sealed class ReportEvidenceTests : GovernanceFixture
{
    [Fact]
    public void Provider_and_status_spans_resume_the_product_trace_without_baggage()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "MessageBridge.Delivery",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData
        };
        ActivitySource.AddActivityListener(listener);
        using var product = new Activity("synthetic");
        product.SetIdFormat(ActivityIdFormat.W3C).Start();
        using var intake = OperationsMetrics.Receive(product.Id)!;
        intake.TraceId.ShouldBe(product.TraceId);
        intake.AddBaggage("secret", "omit-me");
        using var captured = OperationsMetrics.Capture();
        captured.RootElement.GetRawText().ShouldNotContain("omit-me");
        intake.Stop();
        product.Stop();
        using var send = OperationsMetrics.Resume("utility.submit", captured)!;
        send.TraceId.ShouldBe(product.TraceId);
        using var status = OperationsMetrics.Resume("status.publish", captured)!;
        status.TraceId.ShouldBe(product.TraceId);
    }

    [Fact]
    public async Task Read_implies_delivery_and_sent_and_wins_over_failure_at_month_boundary()
    {
        using var s = new Scenario(true);
        var command = await SetupAsync(s);
        await s.SendAsync(command);
        var d = await s.Db.Set<WhatsAppDispatch>().SingleAsync();
        var at = new DateTimeOffset(2026, 1, 31, 18, 29, 59, TimeSpan.Zero);
        var record = new MessageProcessingRecord { CreatedAt = at };
        var attempt = new WhatsAppAttempt
        {
            Number = 1,
            SenderId = "sender",
            ProviderId = "opaque",
            Result = "Accepted",
            StartedAt = at,
            AcceptedAt = at
        };
        DeliveryItem Fact(string kind) => new()
        {
            Id = kind,
            Scope = s.Settings.Scope,
            Attempt = 1,
            Sender = "sender",
            ProviderId = "opaque",
            Kind = kind,
            Received = at.AddSeconds(1)
        };
        var hold = new Coverage { Attempt = 1, Amount = Price.Ceiling, Price = JsonSerializer.Serialize(Price), Outcome = "Free" };
        var evidence = new Funnel(d, record, [attempt], [Fact("failed"), Fact("read"), Fact("read")], [hold], [], null, false);
        var rows = evidence.Rows(1).ToList();
        var cohort = rows.Single(x => !x.Events);
        cohort.Day.Month.ShouldBe(1);
        cohort.Conflict.ShouldBeTrue();
        cohort.Accepted.ShouldBe(1);
        cohort.Failed.ShouldBe(0);
        cohort.Estimate.ShouldBe(0m);
        cohort.Unpriced.ShouldBe(0);
        cohort.Detail.ShouldNotContain(command.PhoneNumber);
        cohort.Detail.ShouldNotContain(d.DestinationDigest);
        var february = rows.Single(x => x.Day.Month == 2);
        february.Requested.ShouldBe(0);
        february.Delivered.ShouldBe(1);
        february.Read.ShouldBe(1);
        february.Sent.ShouldBe(1);
        evidence.Holds.Clear();
        evidence.Rows(2).First().Unpriced.ShouldBe(1);
        evidence.Attempts.Add(new WhatsAppAttempt
        {
            Number = 2,
            SenderId = "sender",
            ProviderId = "other",
            Result = "Accepted",
            StartedAt = at
        });
        var repeated = evidence.Rows(3).First();
        repeated.Accepted.ShouldBe(2);
        repeated.Requested.ShouldBe(1);
        repeated.Retries.ShouldBe(1);
    }

    [Fact]
    public async Task Sender_level_variance_blocks_new_authorizations_until_compared_and_released()
    {
        using var s = new Scenario(true, trackTransactions: true);
        var c = await SetupAsync(s);
        var close = new MonthlyClose(s.Db, s.Settings);
        var month = DateOnly.FromDateTime(Now.AddHours(5.5).Date);
        var input = new Invoice(s.Settings.Sender.WabaId, "", month.AddDays(1 - month.Day), 1, "INR", "base",
            [new("base", 100)], 5, 2, 18, 115);
        await Should.ThrowAsync<CatalogError>(() => close.ImportAsync(input with { Currency = "USD" }, "owner", false));
        await Should.ThrowAsync<CatalogError>(() => close.ImportAsync(input with { Tax = 17 }, "owner", false));
        await Should.ThrowAsync<CatalogError>(() => close.ImportAsync(input with { Account = "wrong" }, "owner", false));
        (await close.ImportAsync(input, "owner", true)).Payable.ShouldBe(115);
        await close.ImportAsync(input, "owner", false);
        await close.ImportAsync(input, "owner", false);
        var statement = await close.History.SingleAsync();
        statement.Frozen.ShouldBeTrue();
        await Should.ThrowAsync<CatalogError>(() => close.ReleaseAsync(statement.Id, "finance", "review"));
        await using (var tx = await s.Catalog.LockAsync())
        {
            (await new Authorization(s.Db, s.Settings).AuthorizeAsync(c, null)).Reason.ShouldBe("StatementFrozen");
        }
        var corrected = input with { Revision = 2, Lines = [new("base", 0)], Discount = 0, Adjustment = 0, Tax = 0, Total = 0 };
        await close.ImportAsync(corrected, "owner", false);
        await Should.ThrowAsync<CatalogError>(() => close.ReleaseAsync(statement.Id, "finance", "obsolete"));
        await close.ReleaseAsync(await close.History.MaxAsync(x => x.Id), "finance", "checked");
        statement.ReleasedBy.ShouldBe("finance");
        statement.Frozen.ShouldBeFalse();
        await OperationsMetrics.SampleAsync(s.Db, s.Settings, Now, default);
    }

    [Fact]
    public async Task Live_scope_requires_exact_release_merchant_consent_message_and_revision()
    {
        using var s = new Scenario(true);
        var c = await SetupAsync(s);
        c.TemplateRevision = 1;
        var sender = s.Settings.Sender;
        var release = Guid.NewGuid().ToString("N");
        var original = Environment.GetEnvironmentVariable("MESSAGEBRIDGE_LIVE_RELEASE");
        var secret = "TOKEN_" + release;
        var digest = "DIGEST_" + release;
        var id = Guid.NewGuid();
        try
        {
            sender.Mode = WhatsAppMode.MetaLive;
            sender.AllowedTestSenderId = "";
            sender.AllowedTestRecipient = "";
            sender.WabaId = "111111";
            sender.PhoneNumberId = "222222";
            sender.GraphVersion = "v25.0";
            s.Settings.Environment = "production";
            sender.TokenEnvironmentVariable = secret;
            sender.DigestKeyEnvironmentVariable = digest;
            Environment.SetEnvironmentVariable(secret, new string('a', 40));
            Environment.SetEnvironmentVariable(digest, new string('b', 40));
            sender.Live = new LivePolicy
            {
                Sender = sender.PhoneNumberId,
                Account = sender.WabaId,
                Release = release,
                Approvals = [new(App, Tenant, id, c.ConsentRef, c.MessageId, Now.AddMinutes(30))]
            };
            LivePolicy.Allowed(s.Settings, c, id).ShouldBeFalse();
            sender.Live.Enabled = true;
            LivePolicy.Allowed(s.Settings, c, id).ShouldBeFalse();
            Environment.SetEnvironmentVariable("MESSAGEBRIDGE_LIVE_RELEASE", release);
            LivePolicy.Allowed(s.Settings, c, id).ShouldBeTrue();
            LivePolicy.Allowed(s.Settings, c, Guid.NewGuid()).ShouldBeFalse();
            c.TenantId = "other";
            LivePolicy.Allowed(s.Settings, c, id).ShouldBeFalse();
            sender.AllowedTestSenderId = sender.PhoneNumberId;
            new WhatsAppOptionsValidator().Validate(null, sender).Failed.ShouldBeTrue();
        }
        finally
        {
            Environment.SetEnvironmentVariable("MESSAGEBRIDGE_LIVE_RELEASE", original);
            Environment.SetEnvironmentVariable(secret, null);
            Environment.SetEnvironmentVariable(digest, null);
        }
    }

    [Fact]
    public async Task Batch_projects_only_owned_rows_and_keeps_queue_and_holds_unchanged()
    {
        using var s = new Scenario(true);
        var c = await SetupAsync(s);
        await s.SendAsync(c);
        var db = s.Db;
        var d = await db.Set<WhatsAppDispatch>().SingleAsync();
        var job = new ReportJob(db, s.Settings);
        var sources = db.Set<WhatsAppDispatch>().AsNoTracking().Where(x => x.Scope == s.Settings.Scope);
        await job.ProjectAsync(sources, [d.Id], 1, default);
        await db.SaveChangesAsync();
        var row = await db.Set<ReportRow>().SingleAsync(x => !x.Events);
        row.Pending.ShouldBe(1);
        row.Submitted.ShouldNotBe(default);
        row.Application.ShouldBe(App);
        row.Tenant.ShouldBe(Tenant);
        row.Correlation.ShouldBe(c.CorrelationId);
        row.Held.ShouldBe(0);
        row.Status.ShouldBe("Queued");
        row.Revision.ShouldBe(d.RevisionId.ToString());
        row.Detail.ShouldNotContain(c.PhoneNumber);
        (await db.Set<ReadyWork>().CountAsync()).ShouldBe(1);
        (await db.Set<Coverage>().CountAsync()).ShouldBe(0);
        d.TenantId = "other";
        await db.SaveChangesAsync();
        await Should.ThrowAsync<InvalidOperationException>(() => job.ProjectAsync(sources, [d.Id], 2, default));
        await db.SaveChangesAsync();
        (await db.Set<ReportRow>().AnyAsync(x => x.Generation == 2)).ShouldBeFalse();
    }
}
