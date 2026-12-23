using System.Text.Json;
using MessageBridge.Application.Templates;
using MessageBridge.Infrastructure.Catalog;
using Shouldly;

namespace MessageBridge.Infrastructure.Tests.Utility;

public sealed class TemplateLibraryTests
{
    [Theory]
    [InlineData("verify_account", "NUMBER", "NumericCode", "001234", "A01234")]
    [InlineData("verify_account_2", "NUMBER", "NumericCode", "001234", "123 45")]
    [InlineData("temporary_password", "TEXT", "Code", "a-b_9", "a b")]
    public async Task Account_presets_enforce_the_code_format_for_the_selected_action(
        string name, string type, string expected, string valid, string invalid)
    {
        using var s = new Scenario();
        var draft = await LoadAsync(s, name, "Your code is {{1}}.", [type], ["123456"]);
        draft.BodyFields.Single().Type.ShouldBe(expected);
        TemplateSchema.Validate(draft, new([], [new("1", valid)], [], null), []).ShouldBeNull();
        TemplateSchema.Validate(draft, new([], [new("1", invalid)], [], null), []).ShouldBe("InvalidComponents");
    }

    [Theory]
    [InlineData("verify_transaction_4", "NUMBER", "LastFour", "0012", "123")]
    [InlineData("verify_transaction", "CARD_NUMBER", "LastFour", "0034", "123A")]
    [InlineData("verify_transaction", "CARD_NUMBER", "LastFour", "0034", "12345678")]
    [InlineData("verify_transaction", "AMOUNT", "Amount", "INR 1,000.00", "1,000.123")]
    [InlineData("verify_transaction", "DATE", "DateTime", "24 Dec 2026", "Tomorrow")]
    [InlineData("verify_transaction", "DATE", "DateTime", "24 Dec 2026", "https://example.org/24")]
    [InlineData("verify_transaction", "PHONE_NUMBER", "Phone", "+1 (202) 555-0112", "1234")]
    [InlineData("verify_transaction", "PHONE_NUMBER", "Phone", "+1234567", "1234567890123456")]
    [InlineData("verify_transaction", "PHONE_NUMBER", "Phone", "+123456789012345", "555-ABC-1234")]
    [InlineData("delivery_code_5", "NUMBER", "Number", "15", "1.5")]
    [InlineData("delivery_code_5", "TEXT", "Text", "Order 123", " ")]
    public async Task Context_fields_are_validated_when_sending_a_library_code(
        string name, string type, string expected, string valid, string invalid)
    {
        using var s = new Scenario();
        var draft = await LoadAsync(s, name, "For {{1}} use code {{2}}.", [type, "CODE"], [valid, "123456"]);
        draft.BodyFields[0].Type.ShouldBe(expected);
        var input = new Inputs([], [new("1", valid), new("2", "001234")], [], null);
        TemplateSchema.Validate(draft, input, []).ShouldBeNull();
        input.Body[0] = new("1", invalid);
        TemplateSchema.Validate(draft, input, []).ShouldBe("InvalidComponents");
    }

    [Fact]
    public async Task Missing_and_oversize_library_proofs_block_saving_even_when_the_otp_fields_are_valid()
    {
        using var s = new Scenario();
        var draft = await LoadAsync(s, "verify_account", "Sign in with {{1}}.", ["NUMBER"], ["123456"]);
        foreach (var proof in new[] { null, "", new string('a', 8193) })
        {
            var edit = draft with { LibraryProof = proof };
            (await s.Catalog.InspectAsync(edit, false)).ShouldContain(i => i.BlocksSave);
            await Assert.ThrowsAsync<CatalogError>(() => s.Catalog.SaveAsync(new(edit), "alpha", s.Keys));
        }
        s.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Unsupported_authentication_rows_are_preview_only()
    {
        using var s = new Scenario();
        var basic = new
        {
            name = "example",
            body = "Your code is {{1}}.",
            category = "AUTHENTICATION",
            language = "en_US",
            body_param_types = new[] { "CODE" }
        };
        var rows = new object[]
        {
            basic with { name = "unknown_field", body_param_types = ["UNKNOWN", "CODE"], body = "For {{1}} use {{2}}." },
            basic with { name = "two_codes", body_param_types = ["CODE", "CODE"], body = "Use {{1}} and {{2}}." },
            new { name = "with_header", basic.body, basic.category, basic.language, basic.body_param_types, header = "Header" },
            new { name = "with_footer", basic.body, basic.category, basic.language, basic.body_param_types, footer = "Footer" },
            new { name = "with_action", basic.body, basic.category, basic.language, basic.body_param_types,
                buttons = new[] { new { type = "QUICK_REPLY", text = "Confirm" } } }
        };
        s.Responses.Enqueue(JsonSerializer.Serialize(new { data = rows }));
        var items = await s.Client.LibraryAsync("en-US", default);
        items.Length.ShouldBe(rows.Length);
        items.ShouldAllBe(item => item.Draft == null);
    }

    [Fact]
    public async Task Utility_mapping_preserves_amounts_and_skips_unsupported_actions()
    {
        using var s = new Scenario();
        s.Responses.Enqueue("""
            {"data":[{"name":"receipt","language":"en_US","category":"UTILITY","body":"Your total is {{1}}.",
              "body_param_types":["AMOUNT"],"body_params":["INR 105.00"],"buttons":[
                {"type":"PHONE_NUMBER","text":"Call"},{"type":"QUICK_REPLY","text":"Received"}]}]}
            """);
        var item = (await s.Client.LibraryAsync("en-US", default)).Single();
        item.Body.ShouldBe("Your total is INR 105.00.");
        var draft = item.Draft.ShouldNotBeNull();
        draft.BodyFields.Single().Type.ShouldBe("Amount");
        var action = draft.Buttons.Single();
        action.Type.ShouldBe("QUICK_REPLY");
        action.Index.ShouldBe(0);
        action.Label.ShouldBe("Received");
    }

    [Fact]
    public async Task Simulated_catalog_returns_usable_localized_presets_without_a_provider_request()
    {
        using var s = new Scenario(simulate: true);
        var items = await s.Client.LibraryAsync("en-GB", default);
        items.Single(i => i.Category == "UTILITY").Body.ShouldContain("Monday");
        var preset = items.Single(i => i.Category == "AUTHENTICATION").Draft.ShouldNotBeNull();
        preset.Locale.ShouldBe("en-GB");
        preset.Authentication!.LibraryTemplateName.ShouldBe(TemplateSchema.PurposeTemplate);
        preset.BodyFields[1].Example.ShouldBe("Vehicle pickup");
        s.Requests.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("", 1)]
    [InlineData("repeated", 8)]
    public async Task Incomplete_pagination_never_returns_partial_results(string cursor, int pages)
    {
        using var s = new Scenario();
        var row = new { name = "reminder", category = "UTILITY", language = "en_US", body = "Reminder" };
        var paging = new { next = "https://example.org", cursors = new { after = cursor } };
        for (var page = 0; page < pages; page++)
        {
            s.Responses.Enqueue(JsonSerializer.Serialize(new { data = new[] { row }, paging }));
        }
        var error = await Assert.ThrowsAsync<CatalogError>(() => s.Client.LibraryAsync("en-US", default));
        error.Status.ShouldBe(502);
        s.Requests.Count.ShouldBe(pages);
    }

    [Theory]
    [InlineData("COPY_CODE", 0, true)]
    [InlineData("COPY_CODE", 1, false)]
    [InlineData("ONE_TAP", 0, false)]
    [InlineData("ONE_TAP", 1, true)]
    [InlineData("ZERO_TAP", 5, true)]
    [InlineData("ZERO_TAP", 6, false)]
    public void Inventory_checks_supported_apps_against_the_returned_otp_action(string action, int count, bool valid)
    {
        var apps = Enumerable.Range(1, count).Select(i => new { package_name = $"com.example.app{i}", signature_hash = "K8a/AINcGX7" });
        var button = new { type = "OTP", otp_type = action, supported_apps = apps };
        var parts = JsonSerializer.SerializeToElement(new object[]
        {
            new { type = "BODY", text = "Your code is {{1}}" },
            new { type = "BUTTONS", buttons = new[] { button } }
        });
        var result = AuthenticationTemplate.Read(parts);
        if (valid)
        {
            result.ShouldNotBeNull().SupportedApps.Length.ShouldBe(count);
            result.OtpType.ShouldBe(action);
        }
        else
        {
            result.ShouldBeNull();
        }
    }

    [Theory]
    [InlineData("""{"type":"HEADER","code_expiration_minutes":5}""")]
    [InlineData("""{"type":"FOOTER","code_expiration_minutes":"5"}""")]
    [InlineData("""{"type":"FOOTER","code_expiration_minutes":1.5}""")]
    [InlineData("""{"type":"FOOTER","code_expiration_minutes":91}""")]
    [InlineData("""{"type":"FOOTER","text":"This code expires soon."}""")]
    public void Inventory_rejects_unrecognized_or_invalid_expiration_notices(string footer)
    {
        var parts = JsonSerializer.SerializeToElement(new object[]
        {
            new { type = "BODY", text = "Your code is {{1}}" },
            JsonSerializer.Deserialize<JsonElement>(footer),
            new { type = "BUTTONS", buttons = new[] { new { type = "OTP", otp_type = "COPY_CODE" } } }
        });
        AuthenticationTemplate.Read(parts).ShouldBeNull();
    }

    private static async Task<Draft> LoadAsync(Scenario s, string name, string body, string[] types, string[] examples)
    {
        var row = new
        {
            name,
            category = "AUTHENTICATION",
            language = "en_US",
            body,
            body_param_types = types,
            body_params = examples
        };
        s.Responses.Enqueue(JsonSerializer.Serialize(new { data = new[] { row } }));
        var item = (await s.Client.LibraryAsync("en-US", default)).Single();
        return item.Draft.ShouldNotBeNull() with { Key = "verification", Purpose = "Requested verification" };
    }
}
