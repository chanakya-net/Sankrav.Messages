using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace MessageBridge.Admin.Tests;

public sealed class ManagerCatalogTests
{
    private const string Templates = "/v1/templates";
    private const string Revisions = "/v1/template-revisions/";
    private const string Operations = "/v1/template-operations/";
    private const string Marker = "private-audit-provider-or-tenant-value";
    private const string PublishPath = "/v1/applications/retail/template-grants/payment_received/en-US";

    internal static async Task<HttpClient> SignInAsync(AdminHost host)
    {
        await host.SeedAsync();
        await host.UpdateAsync(async db => (await db.Set<OperatorAccount>().SingleAsync(a => a.Login == "beta")).Role = "TemplateManager");
        var browser = host.Browser();
        await AdminHost.SignInAsync(browser, "beta");
        return browser;
    }

    [Fact]
    public async Task Large_catalog_remains_browsable_with_search_and_filters()
    {
        await using var host = new AdminHost();
        using var manager = await SignInAsync(host);
        await host.UpdateAsync(db =>
        {
            db.AddRange(Enumerable.Range(0, 10_001).Select(i => new Revision
            {
                Scope = "local:Simulated:",
                Key = "overflow" + i,
                Variant = "Text",
                Locale = "en-US",
                Draft = CatalogFixtures.Receipt
            }));
            return Task.CompletedTask;
        });
        (await manager.GetAsync(Templates)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await manager.GetAsync(Templates + "?cursor=25")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await manager.GetAsync(Templates + "?application=retail")).StatusCode.ShouldBe(HttpStatusCode.OK);
        var found = await SafeAsync(await manager.GetAsync(Templates + "?search=overflow10000&locale=en-US&variant=Text"));
        found.GetProperty("rows").GetArrayLength().ShouldBe(1);
        (await manager.GetAsync(Templates + "?variant=Image")).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    internal static void Only(JsonElement value, string fields) =>
        value.EnumerateObject().Select(p => p.Name).Order().ShouldBe(fields.Split(' ').Order());

    private static async Task<JsonElement> SafeAsync(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync();
        foreach (var field in new[] { Marker, "providerId", "providerName", "claims", "scheduledBy", "grantId", "\"sample\":" })
        {
            body.ShouldNotContain(field);
        }
        return JsonSerializer.Deserialize<JsonElement>(body);
    }

    [Theory]
    [InlineData("UTILITY", "service_reminder")]
    [InlineData("AUTHENTICATION", "vehicle_pickup")]
    public async Task Shared_library_starters_preview_save_and_reconcile_in_simulation(string category, string key)
    {
        await using var host = new AdminHost();
        using var manager = await SignInAsync(host);
        const string library = "/v1/template-library?locale=";
        (await manager.GetAsync(library + "unknown")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var rows = await manager.GetFromJsonAsync<LibraryItem[]>(library + "en-US");
        var starter = rows!.Single(i => i.Category == category).Draft!;
        var draft = starter with { Key = key, Purpose = "Garage service" };
        if (starter.Authentication is { } options)
        {
            draft = draft with { Authentication = options with { FixedPurpose = "Vehicle pickup" }, BodyFields = [draft.BodyFields[0]] };
        }
        var preview = await SafeAsync(await manager.PostAsJsonAsync("/v1/template-preview", draft));
        preview.GetProperty("issues").GetArrayLength().ShouldBe(0);
        preview.GetProperty("body").GetString()!.ShouldContain(category == "UTILITY" ? "Monday" : "Vehicle pickup");
        var saved = await SafeAsync(await manager.PostAsJsonAsync(Templates, new DraftEdit(draft)));
        var resource = Revisions + saved.GetProperty("id").GetGuid();
        await SafeAsync(await manager.PostAsJsonAsync(resource + "/submit", new Change(1)));
        await host.ProcessAsync();
        var detail = await SafeAsync(await manager.GetAsync(resource));
        detail.GetProperty("revision").GetProperty("status").GetString().ShouldBe("Approved");
    }

    [Fact]
    public async Task Shared_draft_submission_keeps_published_version_until_Admin_releases_it()
    {
        await using var host = new AdminHost();
        using var manager = await SignInAsync(host);
        using var admin = host.Browser();
        await AdminHost.SignInAsync(admin, "alpha");
        var list = await SafeAsync(await manager.GetAsync(Templates + "?search=payment_received&locale=en-US&variant=Text"));
        var first = list.GetProperty("rows")[0].GetProperty("id").GetGuid();
        (await admin.PostAsJsonAsync(Revisions + first + "/submit", new Change(1))).EnsureSuccessStatusCode();
        await host.ProcessAsync();
        var publish = new Decision(first, "Text", 0, "Publish", Marker, null);
        (await admin.PutAsJsonAsync(PublishPath, publish)).EnsureSuccessStatusCode();

        var edit = new DraftEdit(CatalogFixtures.Receipt with { Proposed = ["garage"] });
        var draft = await SafeAsync(await manager.PostAsJsonAsync(Templates + "/payment_received/revisions", edit));
        var id = draft.GetProperty("id").GetGuid();
        var url = Revisions + id;
        var update = edit with { Version = 1 };
        (await admin.PutAsJsonAsync(url, update)).EnsureSuccessStatusCode();
        (await manager.PutAsJsonAsync(url, update)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        await SafeAsync(await manager.PutAsJsonAsync(url, update with { Version = 2 }));
        var op = await SafeAsync(await manager.PostAsJsonAsync(url + "/submit", new Change(3)));
        Only(op, "id kind created state error due");
        var repeat = await SafeAsync(await manager.PostAsJsonAsync(url + "/submit", new Change(3)));
        repeat.GetProperty("id").GetGuid().ShouldBe(op.GetProperty("id").GetGuid());
        await host.ProcessAsync();
        var detail = await SafeAsync(await manager.GetAsync(url));
        var revision = detail.GetProperty("revision");
        revision.GetProperty("eligible").GetBoolean().ShouldBeTrue();
        revision.GetProperty("status").GetString().ShouldBe("Approved");
        (await manager.PutAsJsonAsync(url, update with { Version = 5 })).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await manager.PostAsJsonAsync(url + "/sync", new Change(5))).StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        var impact = await SafeAsync(await manager.GetAsync(url + "/impact"));
        Only(impact, "asOf rows");
        var apps = impact.GetProperty("rows").EnumerateArray().ToDictionary(x => x.GetProperty("applicationId").GetString()!);
        Only(apps["retail"], "applicationId current eligible enabled");
        apps["retail"].GetProperty("current").GetInt32().ShouldBe(1);
        apps["garage"].GetProperty("current").ValueKind.ShouldBe(JsonValueKind.Null);
        var assigned = await SafeAsync(await manager.GetAsync("/v1/summaries/applications?application=retail"));
        assigned.GetProperty("rows")[0].GetProperty("number").GetInt32().ShouldBe(1);
        foreach (var action in new[] { "Publish", "Withdraw", "Schedule", "Rollback" })
        {
            var attempt = publish with { Revision = id, Version = 1, Action = action };
            (await manager.PutAsJsonAsync(PublishPath, attempt)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        }
        await host.UpdateAsync(async db =>
        {
            (await db.Set<Grant>().SingleAsync()).Current.ShouldBe(first);
            (await db.Set<CatalogOperation>().CountAsync(o => o.RevisionId == id)).ShouldBe(1);
            (await db.Set<AuditEntry>().SingleAsync(a => a.RevisionId == id && a.Action == "Create")).Actor.ShouldBe("beta");
            (await db.Set<WhatsAppDispatch>().AnyAsync()).ShouldBeFalse();
        });
        (await admin.PutAsJsonAsync(PublishPath, publish with { Revision = id, Version = 1 })).EnsureSuccessStatusCode();
        var history = await SafeAsync(await manager.GetAsync(url + "/history"));
        foreach (var item in history.EnumerateArray())
        {
            Only(item, "actor action at version");
        }
        history.GetRawText().ShouldContain("beta");
        history.GetRawText().ShouldContain("provider");
    }

    [Theory]
    [InlineData("Text")]
    [InlineData("SecureLink")]
    [InlineData("Attachment")]
    [InlineData("Image")]
    public async Task Manager_preview_save_and_submit_return_only_authoring_data(string variant)
    {
        await using var host = new AdminHost();
        using var manager = await SignInAsync(host);
        var template = variant == "SecureLink" ? CatalogFixtures.Examples().First(x => x.Variant == variant) : CatalogFixtures.Receipt;
        var draft = template with { Key = "test_case", Variant = variant };
        var preview = await SafeAsync(await manager.PostAsJsonAsync("/v1/template-preview", draft));
        Only(preview, "header body footer buttons issues advice");
        using var invoice = typeof(ManagerCatalogTests).Assembly.GetManifestResourceStream("invoice.pdf")!;
        using var sample = new MemoryStream();
        await invoice.CopyToAsync(sample);
        var edit = variant switch
        {
            "Attachment" => new DraftEdit(draft, Sample: Convert.ToBase64String(sample.ToArray()), Mime: "application/pdf"),
            "Image" => new DraftEdit(draft,
                Sample: "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=",
                Mime: "image/png"),
            _ => new DraftEdit(draft)
        };
        var saved = await SafeAsync(await manager.PostAsJsonAsync(Templates, edit));
        Only(saved, "id key locale variant number version status stop changed observed nextSync reason sampleType canSync eligible draft");
        var path = Revisions + saved.GetProperty("id").GetGuid();
        var op = await SafeAsync(await manager.PostAsJsonAsync(path + "/submit", new Change(1)));
        await host.ProcessAsync();
        var progress = await SafeAsync(await manager.GetAsync(Operations + op.GetProperty("id").GetGuid()));
        progress.GetProperty("state").GetString().ShouldBe("Done");
        var detail = await SafeAsync(await manager.GetAsync(path));
        detail.GetProperty("revision").GetProperty("status").GetString().ShouldBe("Approved");
    }

    [Fact]
    public async Task Rejects_foreign_suggestions_unexpected_properties_and_invalid_review_without_queueing()
    {
        await using var host = new AdminHost();
        using var manager = await SignInAsync(host);
        var draft = CatalogFixtures.Receipt with { Key = "check_input" };
        var foreign = new DraftEdit(draft with { Proposed = ["another-workspace"] });
        (await manager.PostAsJsonAsync(Templates, foreign)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await manager.PostAsJsonAsync(Templates, new { draft, role = "Admin" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var invalidType = draft with { BodyFields = [draft.BodyFields[0] with { Type = Marker }] };
        using var invalid = await manager.PostAsJsonAsync(Templates, new DraftEdit(invalidType));
        invalid.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var error = await invalid.Content.ReadAsStringAsync();
        error.ShouldContain("Select a supported type");
        error.ShouldNotContain(Marker);
        var malformed = draft with { BodyFields = [null!] };
        (await manager.PostAsJsonAsync("/v1/template-preview", malformed)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var saved = await SafeAsync(await manager.PostAsJsonAsync(Templates, new DraftEdit(draft with { Body = "" })));
        var url = Revisions + saved.GetProperty("id").GetGuid() + "/submit";
        (await manager.PostAsJsonAsync(url, new Change(1))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        await host.UpdateAsync(async db => (await db.Set<CatalogOperation>().AnyAsync()).ShouldBeFalse());
    }

    [Fact]
    public async Task Disabled_provider_writes_do_not_freeze_or_queue_a_manager_draft()
    {
        await using var host = new AdminHost();
        var settings = host.Services.GetRequiredService<CatalogSettings>();
        settings.Sender.Mode = Infrastructure.Providers.WhatsAppMode.MetaTest;
        settings.ProviderWrites = false;
        await host.SeedOperatorsAsync();
        await host.UpdateAsync(async db => (await db.Set<OperatorAccount>().SingleAsync(a => a.Login == "beta")).Role = "TemplateManager");
        using var manager = host.Browser();
        await AdminHost.SignInAsync(manager, "beta");
        var saved = await SafeAsync(await manager.PostAsJsonAsync(Templates, new DraftEdit(CatalogFixtures.Receipt)));
        var path = Revisions + saved.GetProperty("id").GetGuid();
        (await manager.PostAsJsonAsync(path + "/submit", new Change(1))).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        await host.UpdateAsync(async db =>
        {
            (await db.Set<CatalogOperation>().AnyAsync()).ShouldBeFalse();
            (await db.Set<Revision>().SingleAsync()).Status.ShouldBe("Draft");
        });
    }

    [Fact]
    public async Task Foreign_ids_and_raw_rejection_evidence_never_reach_a_manager()
    {
        await using var host = new AdminHost();
        using var manager = await SignInAsync(host);
        var row = new Revision
        {
            Scope = "local:Simulated:",
            Key = "rejection",
            Variant = "Text",
            Locale = "en-US",
            Draft = CatalogFixtures.Receipt,
            ProviderName = Marker,
            ProviderId = Marker,
            Reason = Marker,
            Status = "Rejected",
            Category = Marker
        };
        var foreign = new Revision { Scope = "green", Key = Marker, Variant = "Text", Locale = "en-US", Draft = CatalogFixtures.Receipt };
        var op = new CatalogOperation { RevisionId = row.Id, Kind = "Create", State = "Done", Error = Marker };
        var other = new CatalogOperation { RevisionId = foreign.Id, Kind = "Create" };
        await host.UpdateAsync(db =>
        {
            db.AddRange(row, foreign, op, other, new AuditEntry
            {
                Scope = row.Scope,
                RevisionId = row.Id,
                Reason = Marker,
                Actor = Marker,
                Action = Marker
            });
            return Task.CompletedTask;
        });
        var result = await SafeAsync(await manager.GetAsync(Templates + "?search=" + Marker));
        result.GetProperty("rows").GetArrayLength().ShouldBe(0);
        (await manager.GetAsync(Operations + other.Id)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        foreach (var suffix in new[] { "", "/history", "/impact" })
        {
            (await manager.GetAsync(Revisions + foreign.Id + suffix)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            await SafeAsync(await manager.GetAsync(Revisions + row.Id + suffix));
        }
        await SafeAsync(await manager.GetAsync(Operations + op.Id));
        await SafeAsync(await manager.PostAsJsonAsync(Revisions + row.Id + "/sync", new Change(1)));
    }

    [Fact]
    public async Task Paused_applications_remain_visible_but_cannot_be_proposed()
    {
        await using var host = new AdminHost();
        using var manager = await SignInAsync(host);
        await host.UpdateAsync(async db => (await db.Set<Product>().SingleAsync(p => p.ApplicationId == "garage")).Enabled = false);
        var list = await SafeAsync(await manager.GetAsync(Templates));
        var revision = list.GetProperty("rows")[0].GetProperty("id").GetGuid();
        var impact = await SafeAsync(await manager.GetAsync(Revisions + revision + "/impact"));
        var paused = impact.GetProperty("rows").EnumerateArray().Single(x => x.GetProperty("applicationId").GetString() == "garage");
        paused.GetProperty("enabled").GetBoolean().ShouldBeFalse();
        paused.GetProperty("eligible").GetBoolean().ShouldBeFalse();
        list.GetProperty("apps").EnumerateArray().Select(x => x.GetString()).ShouldNotContain("garage");
    }
}
