using System.Text.Json;
using MessageBridge.Admin;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Governance;
using MessageBridge.Infrastructure.Identity;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.IntegrationTests.Fixtures;
using MessageBridge.IntegrationTests.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MessageBridge.IntegrationTests;

[Collection(IntegrationTestCollection.Name)]
public sealed class OperatorProjectionTests(IntegrationEnvironmentFixture fixture)
{
    private const string Issuer = "https://identity.synthetic.test";
    private const string Product = "messages-sim";
    private const string Foreign = "green";
    private const string Marker = "private-provider-reference";
    private readonly CatalogSettings _settings = new();
    private readonly EphemeralDataProtectionProvider _keys = new();
    private readonly IConfiguration _config = new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?> { ["OperatorAccess:IssuanceEnabled"] = "true" }).Build();
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static DefaultHttpContext Context(OperatorAccount actor)
    {
        var c = new DefaultHttpContext();
        c.Items[typeof(OperatorSession)] = new OperatorSession { Account = actor, Issuer = Issuer, Product = Product };
        return c;
    }

    private OperatorAccount Member(string login, string? role = "TemplateManager") =>
        new() { Scope = _settings.Scope, Login = login, Role = role, Created = Now.AddDays(-3) };

    private static OperatorIdentityLink Link(OperatorAccount member, string state = "active") => new()
    {
        Scope = member.Scope,
        AccountId = member.Id,
        Issuer = Issuer,
        Product = Product,
        Subject = "subject-" + member.Login,
        State = state,
        LinkedAt = state == "active" ? Now : null,
        ProtectedAt = state == "active" ? Now : null
    };

    private static OperatorInvitation Invite(OperatorAccount admin, string alias, bool expired = false) => new()
    {
        Scope = admin.Scope,
        Issuer = Issuer,
        Product = Product,
        ClientId = "messages-sim-web-local",
        Alias = alias,
        CreatorId = admin.Id,
        CreatorVersion = admin.AccessVersion,
        Created = expired ? Now.AddDays(-1) : Now,
        Expires = expired ? Now : Now.AddDays(1),
        Verifier = "private-invitation-verifier"u8.ToArray()
    };

    private async Task<JsonElement> PageAsync(HttpContext context, MessageBridgeDbContext db, string query = "")
    {
        context.Request.QueryString = new QueryString(query);
        var clock = new Clock();
        var service = new InvitationService(db, _settings, _config, clock);
        using var services = new ServiceCollection().AddSingleton(_config).BuildServiceProvider();
        context.RequestServices = services;
        var page = JsonSerializer.SerializeToElement(await TeamApi.PageAsync(context, db, _settings, service, _keys, clock),
            JsonSerializerOptions.Web);
        Assert.DoesNotContain(Foreign, page.GetRawText());
        Assert.DoesNotContain("verifier", page.GetRawText());
        Assert.DoesNotContain("subject-", page.GetRawText());
        return page;
    }

    [Fact]
    public async Task Team_paging_combines_scoped_members_and_invitations_and_binds_the_cursor_to_session_and_filters()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        var admin = Member("anika", "Admin");
        var foreign = new OperatorAccount { Scope = Foreign, Login = "green-admin", Role = "Admin" };
        var manager = Member("ravi");
        manager.Enabled = false;
        var accepted = Invite(admin, manager.Login);
        accepted.Verifier = null;
        accepted.Closed = Now;
        accepted.State = "Accepted";
        accepted.AccountId = manager.Id;
        db.AddRange(admin, Link(admin), manager, accepted, foreign, Invite(foreign, "green-invitation"),
            Invite(admin, "expired-credential", true), Member("held", null));
        db.AddRange(Enumerable.Range(0, 26).Select(i => Invite(admin, FormattableString.Invariant($"author-{i:00}"))));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var ctx = Context(admin);
        var first = await PageAsync(ctx, db);
        Assert.Equal(25, first.GetProperty("items").GetArrayLength());
        var cursor = "?cursor=" + first.GetProperty("next").GetString();
        var second = await PageAsync(ctx, db, cursor);
        Assert.Equal(JsonValueKind.Null, second.GetProperty("next").ValueKind);
        var rows = first.GetProperty("items").EnumerateArray().Concat(second.GetProperty("items").EnumerateArray()).ToArray();
        Assert.Equal(30, rows.Select(row => row.GetProperty("id").GetGuid()).Distinct().Count());
        Assert.Equal("Active", rows[0].GetProperty("state").GetString());
        Assert.Equal("anika", rows[1].GetProperty("creator").GetString());
        Assert.Equal("Accepted", rows[^2].GetProperty("state").GetString());
        Assert.Equal("Disabled", rows[^1].GetProperty("state").GetString());
        Assert.Equal("restore", rows[^1].GetProperty("actions")[0].GetString());
        var expired = await PageAsync(ctx, db, "?state=Expired");
        Assert.Equal("expired-credential", Assert.Single(expired.GetProperty("items").EnumerateArray()).GetProperty("alias").GetString());
        var open = await PageAsync(ctx, db, "?state=Open&alias=author-25");
        var invite = Assert.Single(open.GetProperty("items").EnumerateArray());
        Assert.Equal("replace", invite.GetProperty("actions")[0].GetString());
        Assert.Equal("revoke", invite.GetProperty("actions")[1].GetString());
        Assert.Equal(400, (await Assert.ThrowsAsync<CatalogError>(() => PageAsync(Context(admin), db, cursor))).Status);
        Assert.Equal(400, (await Assert.ThrowsAsync<CatalogError>(() => PageAsync(ctx, db, cursor + "&state=Open"))).Status);
    }

    [Fact]
    public async Task Team_state_filters_distinguish_active_provisioning_and_suspended_accounts()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        var admin = Member("anika", "Admin");
        var settingUp = Member("leela");
        var denied = Member("sam");
        var link = Link(denied);
        db.AddRange(admin, Link(admin), settingUp, Link(settingUp, "provisioning"), denied, link,
            new IdentityProductSubject
            {
                Scope = _settings.Scope,
                Issuer = Issuer,
                Product = Product,
                Subject = link.Subject,
                State = "suspended"
            });
        await db.SaveChangesAsync();
        var context = Context(admin);
        foreach (var (filter, expected) in new[] { ("Active", "anika"), ("Setting%20up", "leela"), ("Unavailable", "sam") })
        {
            var page = await PageAsync(context, db, "?state=" + filter);
            Assert.Equal(expected, Assert.Single(page.GetProperty("items").EnumerateArray()).GetProperty("alias").GetString());
        }
    }

    [Fact]
    public async Task Admin_access_audit_resolves_scoped_targets_and_omits_verification_material()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        var admin = Member("anika", "Admin");
        var manager = Member("leela");
        var invite = Invite(admin, "ravi");
        var foreign = new OperatorAccount { Scope = Foreign, Login = "green-admin", Role = "Admin" };
        db.AddRange(admin, manager, invite, foreign, new AccessEvent
        {
            Scope = admin.Scope,
            Actor = admin.Login,
            ActorId = admin.Id,
            InvitationId = invite.Id,
            State = "Open",
            At = Now.AddHours(-1),
            InputHash = Marker
        }, new AccessEvent
        {
            Scope = admin.Scope,
            Actor = admin.Login,
            ActorId = admin.Id,
            TargetId = manager.Id,
            State = "Disabled",
            At = Now
        }, new AccessEvent { Scope = Foreign, Actor = foreign.Login, TargetId = foreign.Id, At = Now, State = "Disabled" });
        await db.SaveChangesAsync();
        var result = await Management.AuditAsync(new TemplateCatalog(db, _settings), new Accounts(db, _settings), _settings, db);
        var rows = JsonSerializer.SerializeToElement(result, JsonSerializerOptions.Web).GetProperty("access");
        Assert.Equal(2, rows.GetArrayLength());
        Assert.Equal("leela", rows[0].GetProperty("targetAlias").GetString());
        Assert.Equal(admin.Id, rows[0].GetProperty("actorId").GetGuid());
        Assert.Equal(manager.Id, rows[0].GetProperty("targetId").GetGuid());
        Assert.Equal("ravi", rows[1].GetProperty("targetAlias").GetString());
        Assert.DoesNotContain(Marker, rows.GetRawText());
        Assert.DoesNotContain(Foreign, rows.GetRawText());
    }

    [Fact]
    public async Task Restricted_template_history_discloses_only_local_aliases_and_known_actions()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        var manager = Member("leela");
        var foreign = new OperatorAccount { Scope = Foreign, Login = "green-admin", Role = "Admin" };
        var draft = new Revision { Scope = manager.Scope, Key = "invoice", Locale = "en-US", Variant = "Text" };
        var other = new Revision { Scope = Foreign, Key = "invoice", Locale = "en-US", Variant = "Text" };
        db.AddRange(manager, foreign, draft, other,
            new AuditEntry
            {
                Scope = manager.Scope,
                Actor = manager.Login,
                Action = "Edited",
                RevisionId = draft.Id,
                Reason = Marker,
                At = Now
            },
            new AuditEntry { Scope = manager.Scope, Actor = foreign.Login, Action = Marker, Before = draft.Id, At = Now.AddHours(-1) },
            new AuditEntry { Scope = Foreign, Actor = foreign.Login, Action = "Edited", RevisionId = other.Id, At = Now });
        await db.SaveChangesAsync();
        var repo = new TemplateCatalog(db, _settings);
        var ctx = Context(manager);
        var history = await CatalogViews.HistoryAsync(draft.Id, repo, ctx, db);
        var rows = JsonSerializer.SerializeToElement(history, JsonSerializerOptions.Web);
        Assert.Equal(2, rows.GetArrayLength());
        Assert.Equal("leela", rows[0].GetProperty("actor").GetString());
        Assert.Equal("Edited", rows[0].GetProperty("action").GetString());
        Assert.Equal("Operator", rows[1].GetProperty("actor").GetString());
        Assert.Equal("Updated", rows[1].GetProperty("action").GetString());
        Assert.DoesNotContain(Marker, rows.GetRawText());
        Assert.DoesNotContain(Foreign, rows.GetRawText());
        var missing = await Assert.ThrowsAsync<CatalogError>(() => CatalogViews.HistoryAsync(other.Id, repo, ctx, db));
        Assert.Equal(404, missing.Status);
    }
}
