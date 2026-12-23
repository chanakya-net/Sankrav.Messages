using MessageBridge.Application.Templates;
using Shouldly;

namespace MessageBridge.Application.Tests;

public sealed class UtilitySchemaTests
{
    private static readonly Variable Merchant = new("merchant", "Text", 15, "Demo");
    private const string Prefix = "https://retail.example.com/invoices/";
    private static readonly string[] Prefixes = [Prefix];
    private static readonly ActionButton Link = new(0, "URL", "View", Prefix, "demo", 32);
    private static readonly Draft Receipt = new("payment_received", "Receipt", "Payment receipt", "en-US", "Text",
        "", "Sankrav · {{merchant}}", "", true, [], [Merchant], [], []);

    [Theory]
    [InlineData("Text", "Promod Sharma", true)]
    [InlineData("Text", "Discount Tyres", true)]
    [InlineData("Text", "Special Offers Mart", true)]
    [InlineData("Text", "OTP 123456", false)]
    [InlineData("Reference", "INV/2026-27/1042", true)]
    [InlineData("Reference", "INV//1042", false)]
    [InlineData("Date", "05/01/2027", true)]
    [InlineData("Date", "15/01/2027", true)]
    [InlineData("Date", "05-01-2027", true)]
    [InlineData("Date", "15-01-2027", true)]
    [InlineData("Date", "05.01.2027", true)]
    [InlineData("Date", "15.01.2027", true)]
    [InlineData("Date", "29.2.2028", true)]
    [InlineData("Date", "29-02-2027", false)]
    [InlineData("Date", "01-15-2027", false)]
    [InlineData("Date", "01.15.2027", false)]
    [InlineData("Date", "05.01-2027", false)]
    [InlineData("Date", "29/02/2027", false)]
    [InlineData("Date", "2027-01-15", true)]
    [InlineData("Date", "15 January 2027", true)]
    [InlineData("Date", "15-Jan-2027", true)]
    [InlineData("Date", "January 15, 2027", true)]
    [InlineData("Amount", "Rs. 1,250.00", true)]
    [InlineData("Amount", "₹ 1,250.00", true)]
    [InlineData("Amount", "INR 1,25,000.00", true)]
    [InlineData("Amount", "₹ 1,250.000", false)]
    public void Example_and_message_use_the_same_invoice_rules(string type, string value, bool valid)
    {
        var d = Receipt with { BodyFields = [Merchant with { Type = type, Limit = 64, Example = value }] };
        var input = new Inputs([], [new("merchant", value)], [], null);
        TemplateSchema.Inspect(d, [], false).Any().ShouldBe(!valid);
        TemplateSchema.Validate(d, input, []).ShouldBe(valid ? null : "InvalidComponents");
    }

    [Theory]
    [InlineData("shop_name", "Discount Tyres")]
    [InlineData("client", "Promod Sharma")]
    [InlineData("merchant", "Special Offers Mart")]
    [InlineData("offer", "Offer Road Motors")]
    public void Text_fields_validate_values_independently_of_template_wording(string name, string value)
    {
        var field = new Variable(name, "Text", 64, value);
        var d = Receipt with { Body = "Invoice from {{" + name + "}}", BodyFields = [field] };
        TemplateSchema.Inspect(d, [], false).ShouldBeEmpty();
        TemplateSchema.Validate(d, new([], [new(name, value)], [], null), []).ShouldBeNull();
        TemplateSchema.Inspect(d with { Footer = "Buy now 20% off" }, [], false).ShouldNotBeEmpty();
        TemplateSchema.Inspect(d with { Header = "Special offers" }, [], false).ShouldNotBeEmpty();
    }

    [Theory]
    [InlineData("Total after discount is final.", true)]
    [InlineData("Discount applied to this invoice.", true)]
    [InlineData("Use your discount code.", false)]
    [InlineData("DISCOUNT   CODES", false)]
    [InlineData("Enter a discount-code.", false)]
    [InlineData("20% off", false)]
    public void Invoice_wording_allows_discount_but_blocks_solicitations(string body, bool valid)
    {
        var draft = Receipt with { Body = body, BodyFields = [] };
        TemplateSchema.Inspect(draft, [], false).Any().ShouldBe(!valid);
    }

    [Fact]
    public void Incomplete_drafts_show_actionable_issues()
    {
        var d = Receipt;
        Draft[] bad =
        [
            d with { Key = "Sale!" }, d with { Key = new string('a', 65) }, d with { Name = "" },
            d with { Name = new string('x', 101) }, d with { Purpose = "" }, d with { Purpose = new string('x', 241) },
            d with { Variant = "Video" }, d with { Variant = "Image", Header = "logo" },
            d with { Variant = "Attachment", HeaderFields = [Merchant] }, d with { Variant = "Image" },
            d with { Body = "" }, d with { Body = new string('a', 1025) }, d with { Header = new string('a', 61) },
            d with { HeaderFields = [Merchant, Merchant] }, d with { Footer = new string('a', 61) },
            d with { Footer = "{{bad}}" }, d with { Footer = "}" }, d with { Body = "20% off" },
            d with { Header = "verification code" }, d with { Body = "https://bad" },
            d with { Body = "{{" }, d with { Body = "}}" }, d with { BodyFields = [] },
            d with { BodyFields = [Merchant, Merchant] }, d with { BodyFields = [Merchant with { Name = "1" }] },
            d with { Named = false, BodyFields = [Merchant with { Name = "2" }] },
            d with { BodyFields = [Merchant with { Limit = 0 }] }, d with { BodyFields = [Merchant with { Limit = 1025 }] },
            d with { BodyFields = [Merchant with { Type = "Mixed" }] }, d with { BodyFields = [Merchant with { Example = "" }] },
            d with { Variant = "SecureLink" }, d with { Buttons = [Link, Link, Link] },
            d with { Buttons = [.. Enumerable.Repeat(Link, 11)] }, d with { Buttons = [Link with { Type = "OTP" }] },
            d with { Buttons = [Link with { Limit = 0 }] }, d with { Buttons = [Link with { Limit = 257 }] },
            d with { Buttons = [Link with { Label = "" }] }, d with { Buttons = [Link with { Label = new string('x', 26) }] },
            d with { Buttons = [Link with { Prefix = "https://other/" }] }, d with { Buttons = [Link with { Example = "" }] },
            d with { Buttons = [Link with { Type = "QUICK_REPLY" }] }
        ];
        foreach (var draft in bad)
        {
            TemplateSchema.Inspect(draft, Prefixes, false).ShouldNotBeEmpty();
        }
        TemplateSchema.Inspect(Receipt, Prefixes, false).ShouldBeEmpty();
        TemplateSchema.Preview(Receipt.Body, [Merchant]).ShouldBe("Sankrav · Demo");
        TemplateSchema.Preview(Receipt.Body, []).ShouldContain("missing");
        TemplateSchema.Preview(Receipt.Body, [Merchant with { Example = "" }]).ShouldContain("missing");
    }

    [Fact]
    public void Prefixes_require_fixed_https_paths()
    {
        foreach (var prefix in new[] { "", "http://site/", "https://name@site/", "https://site/?value", "https://site/#anchor",
                     "https://example.blob.core.windows.net/", "https://site/path" })
        {
            TemplateSchema.Trusted(prefix, [prefix]).ShouldBeFalse();
        }
    }

    [Fact]
    public void Validate_ordered_inputs_and_button_indexes()
    {
        var quick = new ActionButton(1, "QUICK_REPLY", "Confirm", "", "yes", 12);
        var d = Receipt with { Variant = "SecureLink", Buttons = [Link, quick] };
        var reply = new ButtonInput(1, "QUICK_REPLY", "confirm");
        var input = new Inputs([], [new("merchant", "Store")], [reply], Prefix + "A%2FB");
        TemplateSchema.Inspect(d, Prefixes, false).ShouldBeEmpty();
        TemplateSchema.Validate(d, input, Prefixes).ShouldBeNull();
        TemplateSchema.Validate(d, input, []).ShouldBe("InvalidButtonUrl");
        foreach (var url in new[] { null, "https://garage.example.com/", Prefix + "../escape", Prefix + "%2e", Prefix + "?q",
            Prefix + "a/../escape", Prefix + "a/%2E%2e/b", Prefix + "ok%2f..%2Fescape", Prefix + "bad%ZZ",
            Prefix + "a#fragment", Prefix + "a?sig=secret", Prefix + "a%5c..", Prefix + "a?", Prefix + "//foreign",
            Prefix + new string('x', 33) })
        {
            TemplateSchema.Validate(d, input with { Url = url }, Prefixes).ShouldBe("InvalidButtonUrl");
        }
        Inputs[] bad =
        [
            input with { Header = [new("1", "bad")] }, input with { Body = [] }, input with { Buttons = [] },
            input with { Buttons = [reply with { Index = 2 }] }, input with { Buttons = [reply with { Type = "URL" }] },
            input with { Buttons = [reply with { Value = "!" }] }, input with { Buttons = [reply, reply] }
        ];
        foreach (var values in bad)
        {
            TemplateSchema.Validate(d, values, Prefixes).ShouldBe("InvalidComponents");
        }
        foreach (var value in new[] { "", new string('x', 16), "a\nb", "https://site/", "OTP 123456", "{", "}" })
        {
            var values = input with { Body = [new("merchant", value)] };
            TemplateSchema.Validate(d, values, Prefixes).ShouldBe("InvalidComponents");
        }
        var text = Receipt with { Buttons = [Link] };
        var payment = input with { Buttons = [new(0, "URL", "token")], Url = null };
        TemplateSchema.Validate(text, payment, Prefixes).ShouldBeNull();
        TemplateSchema.Validate(text, payment with { Url = Prefix + "other" }, Prefixes).ShouldBe("InvalidComponents");
    }

    [Fact]
    public async Task Utility_job_must_be_protected()
    {
        var handler = new UtilityHandler(new Delivery(), new UtilityValidator());
        var job = new UtilityJob("garage", "route", new byte[64]);
        (await handler.Handle(job, default)).Value.ShouldBe("Simulated");
        foreach (var payload in new byte[][] { [], new byte[65565], null! })
        {
            (await handler.Handle(job with { Ciphertext = payload }, default)).IsError.ShouldBeTrue();
        }
    }

    private sealed class Delivery : IUtilityDelivery
    {
        public Task<string> DeliverAsync(UtilityJob job, CancellationToken token) => Task.FromResult("Simulated");
    }
}
