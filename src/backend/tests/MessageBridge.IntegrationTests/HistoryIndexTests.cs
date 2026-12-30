using System.Data.Common;
using System.Security.Claims;
using MessageBridge.Admin;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Governance;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.Infrastructure.Reporting;
using MessageBridge.IntegrationTests.Fixtures;
using MessageBridge.IntegrationTests.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Shouldly;

namespace MessageBridge.IntegrationTests;

// Explains the SQL the API really sends, on filled tables and with normal planner settings.
[Collection(IntegrationTestCollection.Name)]
public sealed class HistoryIndexTests(IntegrationEnvironmentFixture fixture) : GovernanceFixture
{
    private const int Size = 5000;

    [Fact]
    public async Task The_audit_page_reads_each_recent_history_from_its_index()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        await SendAsync(UtilityRouteTests.Link(Retail));
        await DrainAsync();
        await FillHistoryAsync(db, await db.Set<WhatsAppDispatch>().Select(d => d.Id).FirstAsync());
        var sent = new Capture();
        await using var reader = Reader(sent);
        await Management.AuditAsync(new TemplateCatalog(reader, _settings), new Accounts(reader, _settings), _settings, reader);
        (await ExplainAsync(sent, "FROM \"AuditEntry\"")).ShouldContain("IX_AuditEntry_Scope_At");
        (await ExplainAsync(sent, "FROM contact_fact")).ShouldContain("IX_contact_fact_Scope_Recorded");
        (await ExplainAsync(sent, "FROM delivery_review")).ShouldContain("IX_delivery_review_At_All");
    }

    [Theory]
    [InlineData("desc")]
    [InlineData("asc")]
    public async Task The_message_report_reads_its_first_page_from_the_index(string order)
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        var first = new DateOnly(2026, 1, 1);
        db.AddRange(Enumerable.Range(0, Size).Select(i => new ReportRow
        {
            Scope = _settings.Scope,
            Dispatch = Guid.NewGuid(),
            Day = first.AddDays(i % 60),
            Submitted = new DateTimeOffset(first.AddDays(i % 60), TimeOnly.MinValue, TimeSpan.Zero).AddSeconds(i),
            Application = i % 2 == 0 ? Retail : Garage,
            Tenant = "shop-demo",
            Processing = "Completed",
            Status = "Sent",
            Detail = "{}"
        }));
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("ANALYZE");
        var sent = new Capture();
        await using var reader = Reader(sent);
        var owner = new ClaimsIdentity([new Claim(ClaimTypes.Name, "owner")], "test");
        var context = new DefaultHttpContext { User = new ClaimsPrincipal(owner) };
        await new ReportApi(reader, _settings, new EphemeralDataProtectionProvider()).ReadAsync(context,
            new Selection(null, null, null, null, null, null, first, first.AddDays(59), null, null, order, null, null), "list");
        (await ExplainAsync(sent, "FROM report_row")).ShouldContain("IX_report_row_Scope_Events_Submitted_Dispatch_Day");
    }

    private async Task FillHistoryAsync(MessageBridgeDbContext db, Guid dispatch)
    {
        for (var i = 0; i < Size; i++)
        {
            var at = _now.AddMinutes(-i);
            db.Add(new AuditEntry { Scope = _settings.Scope, Actor = "alpha", Action = "Change", At = at });
            db.Add(new DeliveryReview
            {
                Id = Guid.NewGuid(),
                DispatchId = dispatch,
                Actor = "alpha",
                Reason = "r",
                Action = "Retry",
                At = at
            });
            db.Add(new ContactFact
            {
                Scope = _settings.Scope,
                Event = Guid.NewGuid().ToString("N"),
                Fingerprint = "f",
                Kind = "Grant",
                Recipient = "r",
                Recorded = at
            });
        }
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("ANALYZE");
    }

    private MessageBridgeDbContext Reader(Capture sent) =>
        new(new DbContextOptionsBuilder<MessageBridgeDbContext>(_options).AddInterceptors(sent).Options);

    private async Task<string> ExplainAsync(Capture sent, string source)
    {
        var original = sent.Commands.Single(c => c.CommandText.Contains(source, StringComparison.Ordinal));
        await using var db = new MessageBridgeDbContext(_options);
        await db.Database.OpenConnectionAsync();
        await using var command = ((NpgsqlConnection)db.Database.GetDbConnection()).CreateCommand();
#pragma warning disable CA2100 // The API built this text; its values stay parameters.
        command.CommandText = "EXPLAIN " + original.CommandText;
#pragma warning restore CA2100
        foreach (var parameter in original.Parameters)
        {
            command.Parameters.Add(parameter);
        }
        var plan = new List<string>();
        await using var rows = await command.ExecuteReaderAsync();
        while (await rows.ReadAsync())
        {
            plan.Add(rows.GetString(0));
        }
        var text = string.Join('\n', plan);
        text.ShouldNotContain("Sort");
        return text;
    }

    private sealed class Capture : DbCommandInterceptor
    {
        internal List<(string CommandText, NpgsqlParameter[] Parameters)> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Commands.Add((command.CommandText, [.. command.Parameters.Cast<NpgsqlParameter>().Select(p => p.Clone())]));
            return ValueTask.FromResult(result);
        }
    }
}
