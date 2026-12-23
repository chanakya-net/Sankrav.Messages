using MessageBridge.Application.Templates;
using MessageBridge.Infrastructure.Catalog;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace MessageBridge.Infrastructure.Tests.Utility;

public sealed class SubmissionTests
{
    [Fact]
    public async Task Original_service_update_can_be_saved_but_cannot_reach_the_provider()
    {
        using var s = new Scenario();
        var corrected = CatalogFixtures.Examples().Single(x => x.Key == "service_update");
        var original = corrected with { Body = "Sankrav · {{merchant}} job {{job}} is {{status}}. Next step {{action}}." };
        var r = await s.Catalog.SaveAsync(new(original), "alpha", s.Keys);
        var failure = await Assert.ThrowsAsync<CatalogError>(() => s.Catalog.QueueAsync(r.Id, 1, true, "alpha"));
        failure.Details.ShouldBeOfType<List<Issue>>().Single().Message.ShouldContain("9 fixed words");
        (await s.Catalog.Operations.AnyAsync()).ShouldBeFalse();
        s.Requests.ShouldBeEmpty();
        await s.Catalog.SaveAsync(new(corrected, 1), "alpha", s.Keys, id: r.Id);
        (await s.Catalog.QueueAsync(r.Id, 2, true, "alpha")).Kind.ShouldBe("Create");
    }

    [Fact]
    public async Task Matching_body_and_footer_block_concurrent_submission_in_same_account_and_locale()
    {
        using var s = new Scenario();
        var draft = CatalogFixtures.Receipt;
        var first = await s.Catalog.SaveAsync(new(draft), "alpha", s.Keys);
        var other = await s.Catalog.SaveAsync(new(draft with { Key = "other" }), "alpha", s.Keys);
        await s.Catalog.QueueAsync(first.Id, 1, true, "alpha");
        await Assert.ThrowsAsync<CatalogError>(() => s.Catalog.QueueAsync(other.Id, 1, true, "alpha"));
        (await s.Catalog.InspectAsync(draft with { Locale = "en-GB" }, false)).ShouldBeEmpty();
        (await s.Catalog.InspectAsync(draft with { Footer = "Changed" }, false)).ShouldBeEmpty();
        s.Settings.Environment = "another";
        (await s.Catalog.InspectAsync(draft, false)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(2388293, "Add fixed words")]
    [InlineData(2388148, "exactly one OTP button")]
    public async Task Refusal_retains_safe_subcode_and_guidance_in_history(int subcode, string guidance)
    {
        using var s = new Scenario();
        var r = await s.Catalog.SaveAsync(new(CatalogFixtures.Receipt), "alpha", s.Keys);
        await s.Catalog.QueueAsync(r.Id, 1, true, "alpha");
        s.Responses.Enqueue(System.Text.Json.JsonSerializer.Serialize(new
        {
            error = new { message = "private sample", code = 100, error_subcode = subcode }
        }));
        await s.Catalog.ProcessAsync(s.Client, default);
        var reason = (await s.Catalog.History.SingleAsync(x => x.Action == "Rejected")).Reason.ShouldNotBeNull();
        reason.ShouldContain(subcode.ToString(System.Globalization.CultureInfo.InvariantCulture));
        reason.ShouldContain(guidance);
        reason.ShouldNotContain("private");
    }

    [Theory]
    [InlineData("A {{1}} B C.", true)]
    [InlineData("A {{1}} B.", false)]
    [InlineData("One two {{a}} three {{b}} four five.", true)]
    [InlineData(" {{merchant}} has received the payment.", false)]
    [InlineData("Your order has been received by {{1}} ", false)]
    [InlineData("Your order details are {{1}} {{2}} today.", false)]
    [InlineData("Please provide your full credit card number.", false)]
    [InlineData("Please check the last four digits of your card number.", true)]
    [InlineData("Your order\tarrived.", false)]
    [InlineData("Your     order arrived.", false)]
    public void Checks_body_rules(string body, bool valid) =>
        TemplateSchema.SubmissionIssues(CatalogFixtures.Receipt with { Body = body }).Any().ShouldBe(!valid);

    [Fact]
    public void Checks_buttons_header_and_named_fields()
    {
        var url = new ActionButton(0, "URL", "Open", "https://example.com/", "id", 20);
        var reply = new ActionButton(1, "QUICK_REPLY", "OK", "", "id", 20);
        var d = CatalogFixtures.Receipt with { Buttons = [url, reply] };
        TemplateSchema.SubmissionIssues(d).ShouldBeEmpty();
        TemplateSchema.SubmissionIssues(d with { Buttons = [url, reply, url] }).Count().ShouldBe(2);
        TemplateSchema.SubmissionIssues(d with { Buttons = [url with { Prefix = new string('a', 1990), Label = "{{sale}}" }] })
            .Count().ShouldBe(2);
        TemplateSchema.SubmissionIssues(d with { Header = "New\nline", BodyFields = [new("v1", "Text", 40, "Demo")] })
            .Count().ShouldBe(2);
        foreach (var example in CatalogFixtures.Examples())
        {
            TemplateSchema.SubmissionIssues(example).ShouldBeEmpty();
        }
    }
}
