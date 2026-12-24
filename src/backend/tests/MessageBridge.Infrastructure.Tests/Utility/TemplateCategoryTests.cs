using System.Text.Json;
using Google.Protobuf.WellKnownTypes;
using MessageBridge.Application.Templates;
using MessageBridge.Contracts.V2;
using MessageBridge.Infrastructure.Catalog;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace MessageBridge.Infrastructure.Tests.Utility;

public sealed class TemplateCategoryTests
{
    internal static Draft Otp => new("login_code", "Login", "Requested verification", "en-US", "Text", "", "{{1}}", "",
        false, [], [new("1", "Text", 15, "123456")], [], [])
    {
        Category = "AUTHENTICATION",
        Authentication = new(true, 5)
    };

    private static Draft Contextual(string? purpose) => Otp with
    {
        Authentication = new(true, null) { LibraryTemplateName = "verify_otp_usecase", FixedPurpose = purpose },
        Body = "OTP Code: {{1}}. This is your OTP code for {{2}}. For your security, do not share this code.",
        BodyFields = purpose == null ? [.. Otp.BodyFields, new("2", "Text", 60, "Vehicle pickup")] : Otp.BodyFields
    };

    [Theory]
    [InlineData(null)]
    [InlineData("Estimate approval")]
    public async Task Library_otp_uses_two_body_values_with_fixed_or_caller_supplied_purpose(string? purpose)
    {
        using var s = new Scenario();
        var draft = Contextual(purpose);
        (await s.Catalog.InspectAsync(draft, false)).ShouldBeEmpty();
        TemplateSchema.PreviewBody(draft).ShouldContain("code for " + (purpose ?? "Vehicle pickup"));
        var r = await s.SetupAsync(draft);
        var request = JsonSerializer.SerializeToElement(ProviderSchema.Create(r, null));
        request.GetProperty("library_template_name").GetString().ShouldBe("verify_otp_usecase");
        request.GetProperty("category").GetString().ShouldBe("AUTHENTICATION");
        request.TryGetProperty("components", out _).ShouldBeFalse();
        var button = request.GetProperty("library_template_button_inputs").EnumerateArray().Single();
        button.GetProperty("type").GetString().ShouldBe("OTP");
        button.GetProperty("otp_type").GetString().ShouldBe("COPY_CODE");
        request.GetRawText().ShouldNotContain(purpose ?? "Vehicle pickup");
        var observed = CatalogFixtures.Observe(r);
        ProviderSchema.Matches(r, observed).ShouldBeTrue();
        var changed = JsonSerializer.SerializeToElement(new[] { new { type = "BODY", text = draft.Body + "!" } });
        ProviderSchema.Matches(r, observed with { Components = changed }).ShouldBeFalse();
        var c = Scenario.Request(draft);
        c.TemplateCategory = draft.Category;
        c.ExpiresAtUtc = Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow.AddMinutes(2));
        c.BodyParameters[0].Value = "004812";
        if (purpose == null)
        {
            c.BodyParameters[1].Value = "Vehicle pickup for JC-1042";
        }
        s.Responses.Enqueue("""{"messages":[{"id":"wamid.fixture","message_status":"accepted"}]}""");
        (await s.SendAsync(c)).ShouldBe("Accepted");
        var posted = s.Requests.Single();
        using var payload = JsonDocument.Parse(posted[posted.IndexOf('{')..]);
        var parts = payload.RootElement.GetProperty("template").GetProperty("components");
        parts.GetArrayLength().ShouldBe(2);
        parts[1].GetProperty("parameters")[0].GetProperty("text").GetString().ShouldBe("004812");
        parts[0].GetProperty("type").GetString().ShouldBe("body");
        var parameters = parts[0].GetProperty("parameters");
        parameters.GetArrayLength().ShouldBe(2);
        parameters[0].GetProperty("text").GetString().ShouldBe("004812");
        parameters[1].GetProperty("text").GetString().ShouldBe(purpose ?? "Vehicle pickup for JC-1042");
    }

    [Fact]
    public async Task Purpose_preset_requires_the_single_copy_button_returned_by_Meta()
    {
        using var s = new Scenario();
        var revision = await s.Catalog.SaveAsync(new(Contextual("View intake")), "alpha", s.Keys);
        const string parts = """
            [{"type":"BODY","text":"OTP Code: {{1}}. This is your OTP code for {{2}}. For your security, do not share this code."},
             {"type":"BUTTONS","buttons":[{"type":"URL","text":"Copy code",
              "url":"https://www.whatsapp.com/otp/code/?otp_type=COPY_CODE&code=otp{{1}}"}]}]
            """;
        var rendered = JsonSerializer.Deserialize<JsonElement>(parts);
        var observed = CatalogFixtures.Observe(revision) with { Components = rendered, DeliverySeconds = 600 };
        ProviderSchema.Matches(revision, observed).ShouldBeTrue();
        AuthenticationTemplate.Read(rendered)!.LibraryTemplateName.ShouldBe(TemplateSchema.PurposeTemplate);
        var button = rendered[1].GetProperty("buttons")[0];
        var missing = JsonSerializer.SerializeToElement(new[] { rendered[0] });
        var multiple = JsonSerializer.SerializeToElement(new object[]
        {
            rendered[0], new { type = "BUTTONS", buttons = new[] { button, button } }
        });
        foreach (var invalid in new[] { missing, multiple })
        {
            ProviderSchema.Matches(revision, observed with { Components = invalid }).ShouldBeFalse();
            AuthenticationTemplate.Read(invalid).ShouldBeNull();
        }
    }

    [Fact]
    public void Purpose_rejects_wrong_shapes_unsafe_text_and_fixed_overrides()
    {
        var d = Contextual(null);
        var fixedDraft = Contextual("Vehicle pickup");
        var code = new FieldValue("1", "000321");
        var inputs = new Inputs([], [code, new("2", "Approve estimate #1042")], [], null);
        TemplateSchema.Validate(d, inputs, []).ShouldBeNull();
        TemplateSchema.Validate(fixedDraft, inputs, []).ShouldBe("InvalidComponents");
        TemplateSchema.Validate(d, inputs with { Body = [code] }, []).ShouldBe("InvalidComponents");
        TemplateSchema.Validate(d, inputs with { Body = [code, new("3", "Login")] }, []).ShouldBe("InvalidComponents");
        foreach (var bad in new[] { " ", "New\nline", "{{purpose}}", "https://example.org", "Shop now", new string('a', 61) })
        {
            TemplateSchema.Inspect(Contextual(bad), [], false).ShouldContain(i => i.Field == "otpPurpose" && i.BlocksSave);
            TemplateSchema.Validate(d, inputs with { Body = [code, new("2", bad)] }, []).ShouldBe("InvalidComponents");
        }
        foreach (var invalid in new[]
        {
            d with { Authentication = d.Authentication! with { LibraryTemplateName = "unknown" } },
            d with { Authentication = d.Authentication! with { CopyButtonText = "Copy code" } },
            d with { Authentication = d.Authentication! with { ExpirationMinutes = 91 } },
            d with { Body = "Code {{1}} for {{2}}" }, d with { Locale = "fr-FR" }, d with { BodyFields = Otp.BodyFields },
            Otp with { Authentication = Otp.Authentication! with { FixedPurpose = "Login" } }
        })
        {
            TemplateSchema.Inspect(invalid, [], false).ShouldContain(i => i.BlocksSave);
        }
    }

    [Fact]
    public async Task Library_loads_by_locale_previews_and_protects_otp_fields_in_provider_order()
    {
        using var s = new Scenario();
        await Assert.ThrowsAsync<CatalogError>(() => s.Client.LibraryAsync("en_US&token=oops", default));
        s.Requests.ShouldBeEmpty();
        s.Responses.Enqueue("""
            {"data":[{"name":"reminder","category":"UTILITY","language":"en_US","body":"Your service is on {{1}}.",
            "body_params":["Monday"],"buttons":[{"type":"URL","text":"View","url":"https://example.org"}]}],
            "paging":{"next":"https://example.org","cursors":{"after":"more"}}}
            """);
        s.Responses.Enqueue("""
            {"data":[{"name":"delivery_code_5","category":"AUTHENTICATION","language":"en_US",
            "body":"For {{1}} items in order {{2}}, provide code {{3}}.","body_param_types":["NUMBER","TEXT","CODE"],
            "body_params":["5","#1042","123"]},{"name":"ignored","category":"UTILITY","language":"en_GB","body":"Other"}]}
            """);
        var items = await s.Client.LibraryAsync("en-US", default);
        items.Length.ShouldBe(2);
        s.Requests.All(x => x.StartsWith("/v25.0/message_template_library ", StringComparison.Ordinal)).ShouldBeTrue();
        items[0].Body.ShouldContain("Monday");
        items[0].Draft!.Buttons.Single().Prefix.ShouldBeEmpty();
        var d = items[1].Draft! with { Key = "pickup", Purpose = "Order verification" };
        (await s.Catalog.InspectAsync(d, false)).ShouldBeEmpty();
        foreach (var wrong in new[]
        {
            d with { Locale = "en-GB" }, d with { Body = "Fake " + d.Body }, d with { LibraryProof = "invalid" },
            d with { Authentication = d.Authentication! with { LibraryTemplateName = "other" } },
            d with { BodyFields = [d.BodyFields[0] with { Type = "Text" }, .. d.BodyFields.Skip(1)] }
        })
        {
            (await s.Catalog.InspectAsync(wrong, false)).ShouldContain(i => i.BlocksSave);
        }
        var r = await s.SetupAsync(d);
        ProviderSchema.Matches(r, CatalogFixtures.Observe(r)).ShouldBeTrue();
        var c = Scenario.Request(d);
        c.TemplateCategory = d.Category;
        c.ExpiresAtUtc = Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow.AddMinutes(1));
        c.BodyParameters[2].Value = "009928";
        s.Responses.Enqueue("""{"messages":[{"id":"wamid.fixture","message_status":"accepted"}]}""");
        (await s.SendAsync(c)).ShouldBe("Accepted");
        AssertLibraryCode(s.Requests.Last());
    }

    private static void AssertLibraryCode(string posted)
    {
        using var payload = JsonDocument.Parse(posted[posted.IndexOf('{')..]);
        var parts = payload.RootElement.GetProperty("template").GetProperty("components");
        parts[1].GetProperty("parameters")[0].GetProperty("text").GetString().ShouldBe("009928");
    }

    [Theory]
    [InlineData("ONE_TAP", false)]
    [InlineData("ZERO_TAP", true)]
    public async Task Android_actions_use_the_correct_button_and_validate_readback(string kind, bool library)
    {
        using var s = new Scenario();
        var original = library ? Contextual("View intake") : Otp;
        var draft = original with
        {
            Authentication = original.Authentication! with
            {
                OtpType = kind,
                SupportedApps = [new("com.example.garage", "K8a/AINcGX7")],
                ZeroTapTermsAccepted = kind == "ZERO_TAP",
                AutofillText = library ? null : "Fill code",
                ExpirationMinutes = 3,
                DeliverySeconds = 120
            }
        };
        var r = await s.Catalog.SaveAsync(new(draft), "alpha", s.Keys);
        var request = JsonSerializer.SerializeToElement(ProviderSchema.Create(r, null));
        request.GetProperty("message_send_ttl_seconds").GetInt32().ShouldBe(120);
        var buttons = library ? request.GetProperty("library_template_button_inputs")
            : request.GetProperty("components")[2].GetProperty("buttons");
        var button = buttons.EnumerateArray().Single();
        button.GetProperty("type").GetString().ShouldBe("OTP");
        button.GetProperty("otp_type").GetString().ShouldBe(kind);
        button.GetProperty("supported_apps")[0].GetProperty("package_name").GetString().ShouldBe("com.example.garage");
        if (library)
        {
            request.GetProperty("library_template_body_inputs").GetProperty("code_expiration_minutes").GetInt32().ShouldBe(3);
            button.GetProperty("zero_tap_terms_accepted").GetBoolean().ShouldBeTrue();
        }
        else
        {
            button.GetProperty("autofill_text").GetString().ShouldBe("Fill code");
            button.TryGetProperty("zero_tap_terms_accepted", out _).ShouldBeFalse();
        }
        var observed = CatalogFixtures.Observe(r);
        ProviderSchema.Matches(r, observed).ShouldBeTrue();
        ProviderSchema.Matches(r, observed with { DeliverySeconds = 600 }).ShouldBeFalse();
        var altered = observed.Components.GetRawText().Replace("com.example.garage", "com.example.other", StringComparison.Ordinal);
        ProviderSchema.Matches(r, observed with { Components = JsonSerializer.Deserialize<JsonElement>(altered) }).ShouldBeFalse();
    }

    [Fact]
    public async Task Invalid_actions_apps_terms_and_timeouts_cannot_be_submitted()
    {
        using var s = new Scenario();
        var copy = Otp.Authentication!;
        var app = new AndroidApp("com.example.garage", "K8a/AINcGX7");
        var one = copy with { OtpType = "ONE_TAP", SupportedApps = [app] };
        foreach (var auth in new[]
        {
            copy with { OtpType = "NO_BUTTONS" }, copy with { SupportedApps = [app] }, copy with { AutofillText = "Fill" },
            copy with { DeliverySeconds = 29 }, copy with { DeliverySeconds = 901 }, copy with { DeliverySeconds = 301 },
            one with { SupportedApps = [] }, one with { SupportedApps = [app, app] }, one with { ZeroTapTermsAccepted = true },
            one with { SupportedApps = [app with { PackageName = "9example.garage" }] },
            one with { SupportedApps = [app with { SignatureHash = "1234567890%" }] },
            one with { OtpType = "ZERO_TAP" }, one with { AutofillText = new string('a', 26) }
        })
        {
            await Assert.ThrowsAsync<CatalogError>(() => s.Catalog.SaveAsync(new(Otp with { Authentication = auth }), "alpha", s.Keys));
        }
        s.Requests.ShouldBeEmpty();
        TemplateSchema.Inspect(Otp with { Authentication = copy with { CopyButtonText = new string('a', 40) } }, [], false)
            .ShouldBeEmpty();
    }

    internal static Draft Campaign => CatalogFixtures.Receipt with
    {
        Category = "MARKETING",
        Body = "Save 20% off all bags this weekend at {{merchant}}. Shop now!",
        BodyFields = [new("merchant", "Text", 40, "Demo Shop")]
    };

    [Fact]
    public async Task Marketing_accepts_promotions_but_not_code_delivery_or_sensitive_requests()
    {
        using var s = new Scenario();
        (await s.Catalog.InspectAsync(Campaign, false)).ShouldBeEmpty();
        TemplateSchema.Advice(Campaign).ShouldNotBeNull();
        var internalLabel = CatalogFixtures.Receipt with { Name = "Receipt after verification code" };
        TemplateSchema.Inspect(internalLabel, [], false).ShouldBeEmpty();
        TemplateSchema.Advice(internalLabel).ShouldNotBeNull();
        TemplateSchema.Advice(Campaign with { Footer = "Reply STOP to unsubscribe." }).ShouldBeNull();
        TemplateSchema.Advice(Campaign with { Category = "UTILITY", Body = "Your service offer was updated." }).ShouldNotBeNull();
        foreach (var invalid in new[]
        {
            Campaign with { Category = "UTILITY" },
            Campaign with { Category = "UNKNOWN" },
            Campaign with { Body = "Your code is {{merchant}}. Do not share it." },
            Campaign with { Body = "Your verification code is {{merchant}}. Use it now." },
            Campaign with { Body = "Please share your full card number with {{merchant}} today." },
            Campaign with { Body = "Hello {{merchant}}." },
            Campaign with { Authentication = new(true, 1) }
        })
        {
            (await s.Catalog.InspectAsync(invalid, false)).ShouldNotBeEmpty();
        }
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(90, true)]
    [InlineData(91, false)]
    public async Task Authentication_only_allows_preset_copy_and_optional_expiry(int? minutes, bool valid)
    {
        using var s = new Scenario();
        var draft = Otp with { Authentication = new(false, minutes) };
        (await s.Catalog.InspectAsync(draft, false)).Any().ShouldBe(!valid);
        if (!valid)
        {
            return;
        }
        var revision = await s.Catalog.SaveAsync(new(draft), "alpha", s.Keys);
        var request = JsonSerializer.SerializeToElement(ProviderSchema.Create(revision, null));
        request.GetProperty("category").GetString().ShouldBe("AUTHENTICATION");
        request.GetRawText().ShouldNotContain("123456");
        var parts = request.GetProperty("components");
        parts.GetArrayLength().ShouldBe(minutes.HasValue ? 3 : 2);
        parts[0].GetProperty("add_security_recommendation").GetBoolean().ShouldBeFalse();
        parts[parts.GetArrayLength() - 1].GetProperty("buttons")[0].GetProperty("otp_type").GetString().ShouldBe("COPY_CODE");
        AuthenticationTemplate.Read(parts).ShouldBe(draft.Authentication);
        await s.Catalog.QueueAsync(revision.Id, 1, true, "alpha");
        s.Responses.Enqueue("""{"id":"12345","status":"PENDING","category":"AUTHENTICATION"}""");
        await s.Catalog.ProcessAsync(s.Client, default);
        (await s.Catalog.Revisions.SingleAsync()).Status.ShouldBe("Pending");
    }

    [Fact]
    public async Task Job_reference_is_an_example_and_only_fixed_button_text_is_submitted()
    {
        using var s = new Scenario();
        var draft = Otp with
        {
            Authentication = new(true, 5) { CopyButtonText = "Copy pickup code" },
            BodyFields = [new("1", "Text", 15, "J1042-123456")]
        };
        var revision = await s.Catalog.SaveAsync(new(draft), "alpha", s.Keys);
        var request = JsonSerializer.SerializeToElement(ProviderSchema.Create(revision, null));
        request.GetRawText().ShouldNotContain("J1042");
        request.GetProperty("components")[2].GetProperty("buttons")[0].GetProperty("text").GetString().ShouldBe("Copy pickup code");
        var observed = CatalogFixtures.Observe(revision);
        ProviderSchema.Matches(revision, observed).ShouldBeTrue();
        revision.Draft = draft with { Authentication = new(true, 5) { CopyButtonText = "Copy repair code" } };
        ProviderSchema.Matches(revision, observed).ShouldBeFalse();
        foreach (var bad in new[] { "   ", "Copy {{job}}", "Copy\ncode", "Copy 🎉", "https://example.org", new string('a', 41) })
        {
            var invalid = draft with { Authentication = new(true, 5) { CopyButtonText = bad } };
            TemplateSchema.Inspect(invalid, [], false).ShouldContain(i => i.Field == "copyButtonText" && i.BlocksSave);
        }
        revision.Draft = Otp;
        var defaultButton = JsonSerializer.SerializeToElement(ProviderSchema.Create(revision, null));
        defaultButton.GetProperty("components")[2].GetProperty("buttons")[0].TryGetProperty("text", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task Tampered_otp_or_changed_category_cannot_reach_Meta()
    {
        using var s = new Scenario();
        foreach (var draft in new[]
        {
            Otp with { Variant = "Image" }, Otp with { Header = "Sale" }, Otp with { Named = true },
            Otp with { Body = "Custom {{1}}" }, Otp with { Footer = "Discount" }, Otp with { Authentication = null },
            Otp with { Buttons = [new(0, "QUICK_REPLY", "OK", "", "demo", 10)] },
            Otp with { BodyFields = [new("1", "Text", 15, "another-code")] }
        })
        {
            await Assert.ThrowsAsync<CatalogError>(() => s.Catalog.SaveAsync(new(draft), "alpha", s.Keys));
        }
        var r = await s.Catalog.SaveAsync(new(Campaign), "alpha", s.Keys);
        var changed = Campaign with { Category = "UTILITY" };
        await Assert.ThrowsAsync<CatalogError>(() => s.Catalog.SaveAsync(new(changed, 1), "alpha", s.Keys, id: r.Id));
        await Assert.ThrowsAsync<CatalogError>(() => s.Catalog.SaveAsync(new(changed), "alpha", s.Keys, key: r.Key));
        s.Requests.ShouldBeEmpty();
    }

    [Fact]
    public void Standard_otp_requires_the_original_code_slot_and_no_library_proof()
    {
        foreach (var draft in new[]
        {
            Otp with { BodyFields = [] },
            Otp with { BodyFields = [new("2", "Text", 15, "123456")] },
            Otp with { BodyFields = [new("1", "Amount", 15, "123456")] },
            Otp with { BodyFields = [new("1", "Text", 16, "123456")] },
            Otp with { LibraryProof = "unrelated" }
        })
        {
            TemplateSchema.Inspect(draft, [], false).ShouldContain(i => i.Field == "category" && i.BlocksSave);
            TemplateSchema.Validate(draft, new([], [new("1", "123456")], [], null), []).ShouldBe("InvalidComponents");
        }
    }

    [Fact]
    public async Task Copy_code_inventory_matches_rendered_components_and_rejects_other_button_types()
    {
        using var s = new Scenario();
        var r = await s.Catalog.SaveAsync(new(Otp), "alpha", s.Keys);
        const string json = """
            [{"type":"BODY","text":"*{{1}}* is your verification code. For your security, do not share this code."},
             {"type":"FOOTER","text":"This code expires in 5 minutes."},
             {"type":"BUTTONS","buttons":[{"type":"URL","text":"Copy code",
               "url":"https://www.whatsapp.com/otp/code/?otp_type=COPY_CODE&code_expiration_minutes=5&code=otp{{1}}"}]}]
            """;
        var observed = CatalogFixtures.Observe(r) with { Components = JsonSerializer.Deserialize<JsonElement>(json) };
        ProviderSchema.Matches(r, observed).ShouldBeTrue();
        foreach (var changed in new[]
        {
            json.Replace("COPY_CODE", "ONE_TAP", StringComparison.Ordinal),
            json.Replace("5 minutes", "6 minutes", StringComparison.Ordinal),
            json.Replace("www.whatsapp.com", "example.com", StringComparison.Ordinal)
        })
        {
            ProviderSchema.Matches(r, observed with { Components = JsonSerializer.Deserialize<JsonElement>(changed) }).ShouldBeFalse();
        }
        ProviderSchema.Matches(r, observed with { Category = "MARKETING" }).ShouldBeFalse();
    }

    [Theory]
    [InlineData("J1042-004821", true)]
    [InlineData("0012", true)]
    [InlineData("Abc123456789012", true)]
    [InlineData("Abc1234567890123", false)]
    [InlineData("12 34", false)]
    [InlineData("🎉", false)]
    public async Task Dispatch_binds_an_unmodified_code_to_both_parameters(string value, bool valid)
    {
        using var s = new Scenario();
        await s.SetupAsync(Otp);
        var c = Scenario.Request(Otp);
        c.TemplateCategory = Otp.Category;
        c.ExpiresAtUtc = Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow.AddMinutes(2));
        c.BodyParameters[0].Value = value;
        s.Responses.Enqueue("""{"messages":[{"id":"wamid.fixture","message_status":"accepted"}]}""");
        (await s.SendAsync(c)).ShouldBe(valid ? "Accepted" : "InvalidComponents");
        if (!valid)
        {
            s.Requests.ShouldBeEmpty();
            return;
        }
        var request = s.Requests.Single();
        using var payload = JsonDocument.Parse(request[request.IndexOf('{')..]);
        var parts = payload.RootElement.GetProperty("template").GetProperty("components");
        parts.GetArrayLength().ShouldBe(2);
        parts[0].GetProperty("parameters")[0].GetProperty("text").GetString().ShouldBe(value);
        parts[1].GetProperty("parameters")[0].GetProperty("text").GetString().ShouldBe(value);
        parts[1].GetProperty("sub_type").GetString().ShouldBe("url");
        parts[1].GetProperty("index").GetString().ShouldBe("0");
    }

    [Fact]
    public async Task Expired_or_excessively_long_otp_and_extra_inputs_never_send()
    {
        using var s = new Scenario();
        await s.SetupAsync(Otp);
        var c = Scenario.Request(Otp);
        c.TemplateCategory = Otp.Category;
        (await s.SendAsync(c)).ShouldBe("TemplateUnavailable");
        c.MessageId = Guid.NewGuid().ToString("N");
        c.ExpiresAtUtc = Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow.AddMinutes(-1));
        (await s.SendAsync(c)).ShouldBe("RequestExpired");
        c.MessageId = Guid.NewGuid().ToString("N");
        c.ExpiresAtUtc = Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow.AddMinutes(1));
        c.Buttons.Add(new ButtonValue { Type = "URL", Index = 0, Value = "another" });
        (await s.SendAsync(c)).ShouldBe("InvalidComponents");
        s.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task Marketing_requires_explicit_category_and_matching_approval()
    {
        using var s = new Scenario();
        var r = await s.SetupAsync(Campaign);
        var create = JsonSerializer.SerializeToElement(ProviderSchema.Create(r, null));
        create.GetProperty("category").GetString().ShouldBe("MARKETING");
        var old = Scenario.Request(Campaign);
        UtilityWire.Category(old).ShouldBe("UTILITY");
        (await s.SendAsync(old)).ShouldBe("TemplateUnavailable");
        s.Requests.ShouldBeEmpty();
        var c = Scenario.Request(Campaign);
        c.TemplateCategory = Campaign.Category;
        s.Responses.Enqueue("""{"messages":[{"id":"wamid.fixture","message_status":"accepted"}]}""");
        (await s.SendAsync(c)).ShouldBe("Accepted");
        s.Requests.Count.ShouldBe(1);
        r.Category = "UTILITY";
        r.Eligible(DateTimeOffset.UtcNow, 60).ShouldBeFalse();
    }
}
