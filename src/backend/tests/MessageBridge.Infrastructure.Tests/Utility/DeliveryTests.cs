using System.Text.Json;
using Azure;
using MessageBridge.Contracts.V2;
using MessageBridge.Application.Templates;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Delivery;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace MessageBridge.Infrastructure.Tests.Utility;

public sealed class DeliveryTests
{
    private static Draft Attachment => CatalogFixtures.Receipt with { Variant = "Attachment" };
    private const string Accepted = """{"messages":[{"id":"wamid.fixture","message_status":"accepted"}]}""";

    [Theory]
    [InlineData("15.01.2027", "Special Offers Mart")]
    [InlineData("15-01-2027", "Discount Tyres")]
    public async Task Named_invoice_fields_reach_the_provider_unchanged(string date, string shop)
    {
        using var s = new Scenario();
        var draft = CatalogFixtures.Receipt with
        {
            Body = "Invoice for {{client}} from {{shop_name}} on {{date}}.",
            BodyFields = [new("client", "Text", 64, "Demo"), new("shop_name", "Text", 64, "Store"), new("date", "Date", 32, "01/01/2027")]
        };
        await s.SetupAsync(draft);
        var c = Scenario.Request(draft);
        c.BodyParameters[0].Value = "Promod Sharma";
        c.BodyParameters[1].Value = shop;
        c.BodyParameters[2].Value = date;
        s.Responses.Enqueue(Accepted);
        (await s.SendAsync(c)).ShouldBe("Accepted");
        var request = s.Requests.Single();
        using var payload = JsonDocument.Parse(request[request.IndexOf('{')..]);
        var fields = payload.RootElement.GetProperty("template").GetProperty("components")[0].GetProperty("parameters");
        fields.EnumerateArray().Select(x => x.GetProperty("text").GetString()).ShouldBe(["Promod Sharma", shop, date]);
    }

    [Theory]
    [InlineData("2026/1042?token=A%2fb%3D&v=2", "Rs. 1,250.00")]
    [InlineData("?token=a+b%2F%3D=test", "₹ 1,250.00")]
    public async Task Invoice_values_and_link_suffix_are_preserved(string suffix, string amount)
    {
        using var s = new Scenario();
        var d = CatalogFixtures.Examples().First(x => x.Variant == "SecureLink");
        await s.SetupAsync(d);
        var c = Scenario.Request(d);
        c.Document.Url = d.Buttons[0].Prefix + suffix;
        string[] fields = ["Promod Sharma", "INV/2026-27/1042", "Discount Tyres", amount];
        for (var i = 0; i < fields.Length; i++)
        {
            c.BodyParameters[i].Value = fields[i];
        }
        s.Responses.Enqueue(Accepted);
        (await s.SendAsync(c)).ShouldBe("Accepted");
        var request = s.Requests.Single();
        using var payload = JsonDocument.Parse(request[request.IndexOf('{')..]);
        var components = payload.RootElement.GetProperty("template").GetProperty("components");
        components[0].GetProperty("parameters").EnumerateArray().Select(x => x.GetProperty("text").GetString()).ShouldBe(fields);
        components[1].GetProperty("parameters")[0].GetProperty("text").GetString().ShouldBe(suffix);
        s.Reads.ShouldBe(0);
    }

    [Fact]
    public async Task A_pause_during_managed_media_upload_defers_the_request_without_submitting_it()
    {
        using var s = new Scenario();
        await s.SetupAsync(Attachment);
        var app = await s.Catalog.Registered.SingleAsync(p => p.ApplicationId == "retail");
        app.CredentialVersion = 1;
        s.Db.Add(new ApplicationKey
        {
            Scope = app.Scope,
            ApplicationId = app.ApplicationId,
            Version = 1,
            Master = "test",
            Wrapped = [],
            BrokerUser = "test",
            BrokerHash = "hash",
            ControlHash = "control",
            ReadHash = "read"
        });
        await s.Db.SaveChangesAsync();
        var secret = s.Binding.Secret(1)!;
        s.Settings.Bindings.Remove("retail");
        s.Settings.Runtime["retail"] = new Binding { Policy = "Allow", Secrets = { [1] = secret } };
        await s.Catalog.RegisterAsync("retail", s.File() with { Tenant = "" });
        var c = Scenario.Request(Attachment);
        c.ApplicationOnly = true;
        c.ClearTenantId();
        s.DuringRead = async () =>
        {
            s.Db.Add(new SenderIncident { Scope = app.Scope, Sender = s.Settings.Sender.PhoneNumberId, Code = 190 });
            await s.Db.SaveChangesAsync();
        };
        s.Responses.Enqueue("""{"id":"654321"}""");
        (await s.SendAsync(c)).ShouldBe("Queued");
        s.Db.ChangeTracker.Clear();
        var worker = s.Sender((_, _, _) => throw new InvalidOperationException("Unexpected send"));
        (await worker.RunNextAsync(default)).ShouldBeTrue();
        var dispatch = await s.Db.Set<WhatsAppDispatch>().SingleAsync();
        dispatch.State.ShouldBe("Deferred");
        dispatch.Reason.ShouldBe("SenderPaused");
        (await s.Db.Set<WhatsAppAttempt>().AnyAsync()).ShouldBeFalse();
        s.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_legacy_message_is_not_quarantined_by_an_unrelated_managed_message_id()
    {
        using var s = new Scenario();
        await s.SetupAsync(Attachment);
        var c = Scenario.Request(Attachment);
        s.Db.Add(new MessageProcessingRecord
        {
            DispatchScope = s.Settings.Scope,
            ApplicationId = "alerts",
            TenantId = "",
            MessageId = c.MessageId,
            MessageType = nameof(SendUtilityCommand)
        });
        await s.Db.SaveChangesAsync();
        (await s.SendAsync(c)).ShouldBe("DocumentDenied");
    }

    [Theory]
    [InlineData("accepted", "Accepted", "Used")]
    [InlineData("timeout", "Held", "Held")]
    [InlineData("rejected", "Rejected", "Cleanup")]
    [InlineData("withdraw", "TemplateNotAssigned", "Cleanup")]
    [InlineData("disable", "TemplateUnavailable", "Cleanup")]
    [InlineData("quarantine", "DocumentUnsafe", "Cleanup")]
    [InlineData("final", "SubmissionBlocked", "Cleanup")]
    public async Task Pinned_pdf_and_final_decision(string mode, string expected, string mediaState)
    {
        using var s = new Scenario();
        var r = await s.SetupAsync(Attachment);
        await s.Catalog.RegisterAsync("retail", s.File());
        var c = Scenario.Request(Attachment);
        s.DuringRead = () => mode switch
        {
            "withdraw" => s.Catalog.PublishAsync("retail", r.Key, r.Locale, Scenario.Change(r, 1, "Withdraw"), "beta"),
            "disable" => s.Catalog.StopAsync(r.Id, r.Version, "gamma", "review", false),
            "quarantine" => s.Catalog.RegisterAsync("retail", s.File() with { Clean = false }),
            _ => Task.CompletedTask
        };
        s.Binding.Policy = mode == "final" ? "DenyFinal" : "Allow";
        s.Responses.Enqueue("""{"id":"654321"}""");
        s.Responses.Enqueue(mode switch { "timeout" => mode, "rejected" => """{"error":{"code":100}}""", _ => Accepted });
        (await s.SendAsync(c)).ShouldBe(expected);
        s.Requests[0].ShouldContain(System.Text.Encoding.UTF8.GetString(s.Pdf));
        var attempted = mode is "accepted" or "timeout" or "rejected";
        (await s.Db.Set<WhatsAppAttempt>().CountAsync()).ShouldBe(attempted ? 1 : 0);
        (await s.Db.Set<MediaPreparation>().SingleAsync()).State.ShouldBe(mediaState);
        if (attempted)
        {
            s.Requests[1].ShouldContain("\"to\":\"12025550123\"");
            s.Requests[1].ShouldContain("\"filename\":\"receipt.pdf\"");
            s.Requests[1].ShouldContain("\"id\":\"654321\"");
        }
        c.CorrelationId = "new-trace";
        (await s.SendAsync(c)).ShouldBe(attempted ? expected : "Blocked");
        s.Reads.ShouldBe(1);
        s.Requests.Count.ShouldBe(attempted ? 2 : 1);
    }

    [Theory]
    [InlineData("missing", "DocumentDenied", 0)]
    [InlineData("other", "DocumentDenied", 0)]
    [InlineData("expiry", "DocumentDenied", 0)]
    [InlineData("preflight", "SubmissionBlocked", 0)]
    [InlineData("timeout", "PolicyTimeout", 0)]
    [InlineData("filename", "DocumentUnsafe", 0)]
    [InlineData("size", "DocumentUnsafe", 0)]
    [InlineData("changed", "DocumentChanged", 1)]
    [InlineData("corrupt", "DocumentUnsafe", 1)]
    [InlineData("notfound", "DocumentMissing", 1)]
    [InlineData("etag", "DocumentChanged", 1)]
    [InlineData("outage", "StorageUnavailable", 1)]
    [InlineData("io", "StorageUnavailable", 1)]
    public async Task No_file_fallback(string mode, string reason, int reads)
    {
        using var s = new Scenario();
        await s.SetupAsync(Attachment);
        var c = Scenario.Request(Attachment);
        if (mode == "corrupt")
        {
            s.Pdf = "broken"u8.ToArray();
        }
        if (mode != "missing")
        {
            await s.Catalog.RegisterAsync(mode == "other" ? "garage" : "retail", s.File());
        }
        switch (mode)
        {
            case "changed":
                s.Pdf[0] = 0;
                break;
            case "filename":
                c.Document.Filename = "wrong.pdf";
                break;
            case "preflight":
                s.Binding.Policy = "Deny";
                break;
            case "timeout":
                s.Binding.Policy = "Timeout";
                break;
            case "size":
                s.Settings.MaxBytes = 1;
                break;
            case "expiry":
                s.Db.Entry(await s.Db.Set<RegisteredFile>().SingleAsync()).Property(f => f.Expires).CurrentValue =
                    DateTimeOffset.UtcNow.AddMinutes(-1);
                await s.Db.SaveChangesAsync();
                break;
        }
        s.DuringRead = () => mode switch
        {
            "notfound" => throw new RequestFailedException(404, "missing"),
            "etag" => throw new RequestFailedException(412, "changed"),
            "outage" => throw new RequestFailedException(500, "down"),
            "io" => throw new IOException(),
            _ => Task.CompletedTask
        };
        (await s.SendAsync(c)).ShouldBe(reason);
        s.Reads.ShouldBe(reads);
        s.Requests.ShouldBeEmpty();
        (await s.Db.Set<WhatsAppAttempt>().AnyAsync()).ShouldBeFalse();
    }

    [Theory]
    [InlineData("Text")]
    [InlineData("SecureLink")]
    public async Task Only_approved_values_reach_message_endpoint(string mode)
    {
        using var s = new Scenario();
        var d = CatalogFixtures.Examples().First(x => x.Variant == mode);
        var r = await s.SetupAsync(d);
        var c = Scenario.Request(d);
        s.Responses.Enqueue(Accepted);
        (await s.SendAsync(c)).ShouldBe("Accepted");
        var payload = s.Requests.Single();
        payload.ShouldContain(r.ProviderName);
        payload.ShouldContain("parameter_name");
        if (mode == "SecureLink")
        {
            payload.ShouldContain("a%2Fb%3D");
            payload.ShouldNotContain("https://");
        }
        s.Reads.ShouldBe(0);
        await s.Catalog.StopAsync(r.Id, 1, "beta", "test", true);
        (await s.SendAsync(c)).ShouldBe("Accepted");
        c.MessageId += "-2";
        (await s.SendAsync(c)).ShouldBe("TemplateUnavailable");
        s.Requests.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData("expired", "RequestExpired")]
    [InlineData("locale", "LocaleUnavailable")]
    [InlineData("tenant", "DocumentDenied")]
    [InlineData("template", "TemplateNotAssigned")]
    [InlineData("explicit", "TemplateUnavailable")]
    [InlineData("missing", "InvalidComponents")]
    [InlineData("recipient", "SubmissionBlocked")]
    [InlineData("values", "InvalidComponents")]
    [InlineData("prefix", "InvalidButtonUrl")]
    public async Task Intake_denials_are_terminal(string scenario, string reason)
    {
        using var s = new Scenario();
        var d = CatalogFixtures.Examples().First(x => x.Variant == "SecureLink");
        await s.SetupAsync(d);
        var c = Scenario.Request(d);
        switch (scenario)
        {
            case "expired":
                c.ExpiresAtUtc.Seconds = 1;
                break;
            case "locale":
                c.LanguageCode = "hi-IN";
                break;
            case "tenant":
                c.TenantId = "another";
                break;
            case "template":
                c.TemplateId = "draft";
                break;
            case "explicit":
                c.TemplateRevision = 5;
                break;
            case "missing":
                c.BodyParameters.Clear();
                break;
            case "recipient":
                c.PhoneNumber = "+12025550456";
                break;
            case "values":
                c.BodyParameters[0].Name = "other";
                break;
            case "prefix":
                c.Document.Url = "https://garage.example.com/invoices/demo";
                break;
        }
        (await s.SendAsync(c)).ShouldBe(reason);
        s.Requests.ShouldBeEmpty();
        (await s.Db.Set<WhatsAppDispatch>().SingleAsync()).Reason.ShouldBe(reason);
    }

    [Fact]
    public async Task Positional_header_quick_reply_and_image_match_wire_schema()
    {
        var d = new Draft("sample", "Example", "Service update", "en-GB", "Text", "Job {{1}}", "Ready", "Sankrav", false,
            [new("1", "Text", 12, "J-1")], [], [new(0, "QUICK_REPLY", "Confirm", "", "ack", 12)], []);
        using var s = new Scenario();
        var r = await s.SetupAsync(d);
        var c = Scenario.Request(d);
        c.HeaderParameters.Add(new Contracts.V2.ComponentValue { Name = "1", Value = "J-2" });
        c.Buttons.Add(new Contracts.V2.ButtonValue { Index = 0, Type = "QUICK_REPLY", Value = "confirm-2" });
        s.Responses.Enqueue(Accepted);
        (await s.SendAsync(c)).ShouldBe("Accepted");
        var body = s.Requests.Single();
        body.ShouldContain("J-2");
        body.ShouldContain("en_GB");
        body.ShouldContain("quick_reply");
        body.ShouldNotContain("parameter_name");
        r.Draft = d with { Variant = "Image", Header = "", HeaderFields = [] };
        JsonSerializer.Serialize(Components.Build(r, new Inputs([], [], [new(0, "QUICK_REPLY", "test")], null), "987", null))
            .ShouldContain("\"image\":{\"id\":\"987\"}");
    }
}
