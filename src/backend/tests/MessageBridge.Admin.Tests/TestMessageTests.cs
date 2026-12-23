using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ErrorOr;
using MessageBridge.Contracts.V2;
using MessageBridge.Application.Templates;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Options;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.Infrastructure.Providers;
using MessageBridge.Publisher;
using MessageBridge.Publisher.Requests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace MessageBridge.Admin.Tests;

public sealed class TestMessageTests
{
    private const string Endpoint = "/v1/test-messages";
    private const string Recipient = "+12025550123";
    private static TestRequest Greeting => new(Guid.NewGuid(), "hello_world", null, 0, true);

    [Fact]
    public async Task Simulation_and_anonymous_requests_never_reach_the_publisher()
    {
        await using var host = new AdminHost();
        await host.SeedAsync();
        using var browser = host.Browser();
        (await browser.PostAsJsonAsync(Endpoint, Greeting)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        await AdminHost.SignInAsync(browser, "alpha");
        (await browser.PostAsJsonAsync(Endpoint, Greeting)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        browser.DefaultRequestHeaders.Remove("X-CSRF");
        (await browser.PostAsJsonAsync(Endpoint, Greeting)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData(false, "Queued")]
    [InlineData(true, "Unconfirmed")]
    public async Task Greeting_is_masked_confirmed_and_deduplicated_even_after_timeout(bool timeout, string expected)
    {
        var publisher = new Capture { Timeout = timeout };
        await using var host = new AdminHost(publisher);
        using var browser = await ConfigureAsync(host);
        var info = await browser.GetStringAsync("/v1/session");
        info.ShouldNotContain(Recipient);
        info.ShouldContain("0123");
        var request = Greeting;
        foreach (var app in new[] { "alerts", "bad id" })
        {
            (await browser.PostAsJsonAsync(Endpoint, request with { ApplicationId = app })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        }
        (await browser.PostAsJsonAsync(Endpoint, request with { Confirmed = false })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await browser.PostAsJsonAsync(Endpoint, request with { Template = "other" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var tampered = new { request.RequestId, request.Template, request.Version, request.Revision, request.Confirmed, phone = Recipient };
        (await browser.PostAsJsonAsync(Endpoint, tampered)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        using var sent = await browser.PostAsJsonAsync(Endpoint, request);
        sent.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await sent.Content.ReadFromJsonAsync<TestResult>())!.State.ShouldBe(expected);
        (await browser.PostAsJsonAsync(Endpoint, request)).StatusCode.ShouldBe(HttpStatusCode.OK);
        publisher.Count.ShouldBe(1);
        publisher.Greeting!.PhoneNumber.ShouldBe(Recipient);
        publisher.Greeting.TemplateId.ShouldBe("hello_world");
        var status = Endpoint + "/" + request.RequestId;
        (await browser.GetFromJsonAsync<TestResult>(status))!.State.ShouldBe("Unconfirmed");
        await AdminHost.SignInAsync(browser, "beta");
        (await browser.GetAsync(status)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await browser.PostAsJsonAsync(Endpoint, request)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    private static void AssertMessage(Draft draft, SendUtilityCommand command)
    {
        command.TemplateCategory.ShouldBe(draft.Category);
        command.BodyParameters[0].Value.ShouldBe(draft.BodyFields[0].Example);
        if (draft.Category == "AUTHENTICATION")
        {
            (command.ExpiresAtUtc.Seconds - command.RequestedAtUtc.Seconds).ShouldBe(60);
        }
    }

    private static Draft Example(string category) => category == "AUTHENTICATION"
        ? new Draft("login", "Login", "On sign-in", "en-US", "Text", "", "{{1}}", "", false, [],
            [new("1", "Text", 15, "123456")], [], [])
        {
            Category = category,
            Authentication = new(true, 1)
        }
        : CatalogFixtures.Receipt with { Category = category };

    [Theory]
    [InlineData("utility", "UTILITY")]
    [InlineData("authentication", "AUTHENTICATION")]
    [InlineData("marketing", "MARKETING")]
    public async Task Test_send_pins_category_and_revision_and_uses_saved_examples(string template, string category)
    {
        var publisher = new Capture();
        await using var host = new AdminHost(publisher);
        using var browser = await ConfigureAsync(host);
        await using var scope = host.Services.CreateAsyncScope();
        var catalog = scope.ServiceProvider.GetRequiredService<TemplateCatalog>();
        var settings = scope.ServiceProvider.GetRequiredService<CatalogSettings>();
        var draft = Example(category);
        var revision = new Revision
        {
            Scope = settings.Scope,
            Key = draft.Key,
            Number = 7,
            Locale = draft.Locale,
            Variant = draft.Variant,
            ProviderId = "provider",
            Status = "Approved",
            Category = category,
            Observed = DateTimeOffset.UtcNow,
            Draft = draft
        };
        await host.UpdateAsync(db =>
        {
            db.Add(revision);
            return Task.CompletedTask;
        });
        var request = new TestRequest(Guid.NewGuid(), template, revision.Id, 1, true);
        await ManagedTemplateAsync(host, catalog, revision, request);
        (await browser.PostAsJsonAsync(Endpoint, request)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        await catalog.PublishAsync(TestMessages.Application, draft.Key, draft.Locale,
            new Decision(revision.Id, draft.Variant, 0, "Publish", "Synthetic test", null), "alpha");
        (await browser.PostAsJsonAsync(Endpoint, request with { Version = 2 })).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await browser.PostAsJsonAsync(Endpoint, request)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        publisher.Count.ShouldBe(1);
        var command = publisher.Utility!;
        command.TemplateRevision.ShouldBe(7);
        command.PhoneNumber.ShouldBe(Recipient);
        command.TenantId.ShouldBe("test-shop");
        AssertMessage(draft, command);
        command.MessageId.ShouldBe(request.RequestId.ToString());
        UtilityWire.Valid(command, DateTimeOffset.UtcNow).ShouldBeTrue();
        await host.UpdateAsync(async db => (await db.Set<Revision>().SingleAsync()).Observed = DateTimeOffset.UtcNow.AddDays(-1));
        (await browser.PostAsJsonAsync(Endpoint, request with { RequestId = Guid.NewGuid() })).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        publisher.Count.ShouldBe(1);
    }

    private static async Task ManagedTemplateAsync(AdminHost host, TemplateCatalog catalog, Revision revision, TestRequest request)
    {
        var settings = host.Services.GetRequiredService<CatalogSettings>();
        var config = host.Services.GetRequiredService<IConfiguration>();
        var managed = request with { ApplicationId = "alerts" };
        await host.UpdateAsync(db =>
        {
            db.Add(new Product { Scope = settings.Scope, ApplicationId = "alerts", CredentialVersion = 1 });
            return Task.CompletedTask;
        });
        await catalog.PublishAsync("alerts", revision.Key, revision.Locale,
            new Decision(revision.Id, revision.Variant, 0, "Publish", "Synthetic test", null), "alpha");
        var command = await TestTemplate.CreateAsync(managed, revision, catalog, settings, config);
        command.ApplicationOnly.ShouldBeTrue();
        command.TenantId.ShouldBeEmpty();
        command.ApplicationId.ShouldBe("alerts");
        command.PhoneNumber.ShouldBe(Recipient);
        await Assert.ThrowsAsync<CatalogError>(() => TestTemplate.CreateAsync(
            managed with { Template = "other" }, revision, catalog, settings, config));
    }

    [Fact]
    public async Task Only_the_granted_application_shows_waiting_work_and_other_routes_cannot_test_send()
    {
        var publisher = new Capture();
        await using var host = new AdminHost(publisher);
        using var browser = await ConfigureAsync(host);
        await using var scope = host.Services.CreateAsyncScope();
        var revision = await PublishVariantAsync(scope.ServiceProvider, "Text", "https://test.example.com/");
        var catalog = scope.ServiceProvider.GetRequiredService<TemplateCatalog>();
        var grant = await catalog.Grants.SingleAsync(g => g.Current == revision.Id);
        await host.UpdateAsync(db =>
        {
            db.Add(new Product { Scope = revision.Scope, ApplicationId = "alerts", CredentialVersion = 1 });
            db.Add(new Product { Scope = revision.Scope, ApplicationId = "legacy", Tenants = ["shop"] });
            db.Add(new WhatsAppDispatch
            {
                Id = Guid.NewGuid(),
                ProcessingId = Guid.NewGuid(),
                Scope = revision.Scope,
                GrantId = grant.Id,
                RevisionId = revision.Id,
                ApplicationId = grant.ApplicationId,
                TenantId = TestMessages.Tenant,
                TransactionReference = "waiting",
                DestinationDigest = "synthetic",
                TemplateRevision = "receipt:1",
                Locale = revision.Locale,
                Policy = "MetaTest",
                State = "Preparing"
            });
            return Task.CompletedTask;
        });
        var impact = await browser.GetFromJsonAsync<JsonElement>($"/v1/template-revisions/{revision.Id}/impact");
        var rows = impact.GetProperty("rows").EnumerateArray().ToDictionary(r => r.GetProperty("applicationId").GetString()!);
        rows[grant.ApplicationId].GetProperty("waiting").GetInt32().ShouldBe(1);
        rows["alerts"].GetProperty("waiting").GetInt32().ShouldBe(0);
        foreach (var app in new[] { "alerts", "legacy", "unknown" })
        {
            var request = new TestRequest(Guid.NewGuid(), "utility", revision.Id, revision.Version, true, app);
            (await browser.PostAsJsonAsync(Endpoint, request)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        }
        publisher.Count.ShouldBe(0);
        (await catalog.History.AnyAsync(a => a.Action == TestMessages.Action)).ShouldBeFalse();
    }

    [Fact]
    public async Task Registration_requires_isolated_routes_and_resolves_a_dedicated_publisher()
    {
        var builder = WebApplication.CreateBuilder();
        var config = builder.Configuration;
        config["Admin:TestMessages"] = "true";
        var settings = new CatalogSettings();
        Should.Throw<InvalidOperationException>(() => TestMessages.Register(builder, settings));
        settings.Sender.Mode = WhatsAppMode.MetaTest;
        settings.Sender.AllowedTestRecipient = Recipient;
        settings.Environment = TestMessages.Application;
        var variable = "MB_TEST_" + Guid.NewGuid().ToString("N");
        settings.Bindings[TestMessages.Application] = new Binding { KeyVariable = variable };
        config["Admin:TestLinkPrefix"] = "https://test.example.com/receipts/";
        config["RabbitMq:Host"] = "127.0.0.1";
        config["RabbitMq:Username"] = "fixture";
        config["RabbitMq:Password"] = "fixture";
        config["MessageBridge:Topology:EnvironmentPrefix"] = "local";
        Should.Throw<InvalidOperationException>(() => TestMessages.Register(builder, settings));
        config["MessageBridge:Topology:EnvironmentPrefix"] = TestMessages.Application;
        try
        {
            Environment.SetEnvironmentVariable(variable, Convert.ToBase64String(new byte[32]));
            TestMessages.Register(builder, settings);
            await using var app = builder.Build();
            var options = app.Services.GetRequiredService<IOptions<MessageBridgePublisherOptions>>().Value;
            settings.Bindings[TestMessages.Application].Prefixes.Single().ShouldBe(config["Admin:TestLinkPrefix"]);
            options.AllowedTenantIds.ShouldContain(TestMessages.Tenant);
            options.EnvironmentPrefix.ShouldBe(TestMessages.Application);
            options.UtilityKeyVariable.ShouldBe(variable);
            app.Services.GetRequiredService<IMessageBridgePublisher>().ShouldNotBeNull();
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Theory]
    [InlineData("Image")]
    [InlineData("Attachment")]
    [InlineData("SecureLink")]
    [InlineData("Text")]
    public async Task Variant_uses_only_server_configured_media_and_trusted_examples(string variant)
    {
        await using var host = new AdminHost(new Capture());
        using var browser = await ConfigureAsync(host);
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var settings = services.GetRequiredService<CatalogSettings>();
        var catalog = services.GetRequiredService<TemplateCatalog>();
        var config = services.GetRequiredService<IConfiguration>();
        const string prefix = "https://test.example.com/invoices/";
        var r = await PublishVariantAsync(services, variant, prefix);
        var request = new TestRequest(Guid.NewGuid(), "utility", r.Id, r.Version, true);
        Task<SendUtilityCommand> Build() => TestTemplate.CreateAsync(request, r, catalog, settings, config);
        if (variant is "Attachment" or "Image")
        {
            await Should.ThrowAsync<CatalogError>(Build);
            config["Admin:TestFiles:" + variant] = "fixture-file";
            (await Build()).Document.ObjectRef.ShouldBe("fixture-file");
        }
        else if (variant == "SecureLink")
        {
            (await Build()).Document.Url.ShouldBe(prefix + "demo");
        }
        else
        {
            (await Build()).Buttons.Single().Value.ShouldBe("ok");
        }
        r.Draft = r.Draft with { HeaderFields = [new("shop", "Text", 16, "")] };
        await Should.ThrowAsync<CatalogError>(Build);
    }

    private static async Task<Revision> PublishVariantAsync(IServiceProvider services, string variant, string prefix)
    {
        var catalog = services.GetRequiredService<TemplateCatalog>();
        var settings = services.GetRequiredService<CatalogSettings>();
        var product = await catalog.Products.SingleAsync();
        product.Prefixes = [prefix];
        var button = variant == "SecureLink" ? new ActionButton(0, "URL", "View", prefix, "demo", 64)
            : new ActionButton(0, "QUICK_REPLY", "Okay", "", "ok", 10);
        var draft = CatalogFixtures.Receipt with
        {
            Variant = variant,
            Buttons = [button],
            HeaderFields = [new("shop", "Text", 16, "Test")]
        };
        var r = new Revision
        {
            Scope = settings.Scope,
            Key = draft.Key,
            Locale = draft.Locale,
            Variant = variant,
            Number = 1,
            ProviderId = "fixture",
            Status = "Approved",
            Category = "UTILITY",
            Observed = DateTimeOffset.UtcNow,
            Draft = draft
        };
        var db = services.GetRequiredService<MessageBridgeDbContext>();
        db.Add(r);
        await db.SaveChangesAsync();
        await catalog.PublishAsync(product.ApplicationId, r.Key, r.Locale,
            new Decision(r.Id, variant, 0, "Publish", "Test", null), "alpha");
        return r;
    }

    internal static async Task<HttpClient> ConfigureAsync(AdminHost host)
    {
        var settings = host.Services.GetRequiredService<CatalogSettings>();
        settings.Sender.Mode = WhatsAppMode.MetaTest;
        settings.Environment = TestMessages.Application;
        settings.Sender.AllowedTestRecipient = Recipient;
        settings.Bindings[TestMessages.Application] = new Binding { Tenants = [TestMessages.Tenant] };
        var config = host.Services.GetRequiredService<IConfiguration>();
        config["Admin:TestMessages"] = "true";
        config["Admin:LocalDirectory"] = Directory.CreateDirectory(config["Admin:KeyDirectory"]!).FullName;
        await using var scope = host.Services.CreateAsyncScope();
        var access = scope.ServiceProvider.GetRequiredService<ProductBootstrap>();
        await access.ProvisionAsync(["metatest-bootstrap"]);
        await host.SeedOperatorsAsync();
        var browser = host.Browser();
        await AdminHost.SignInAsync(browser, "alpha");
        return browser;
    }

    internal sealed class Capture : IMessageBridgePublisher
    {
        internal bool Timeout { get; init; }
        internal int Count { get; private set; }
        internal SendWhatsAppMessageRequest? Greeting { get; private set; }
        internal SendUtilityCommand? Utility { get; private set; }

        public Task<ErrorOr<MessageBridgePublisherResult>> PublishWhatsAppMessageAsync(SendWhatsAppMessageRequest request,
            CancellationToken cancellationToken = default)
        {
            Greeting = request;
            return Result();
        }

        public Task<ErrorOr<MessageBridgePublisherResult>> PublishUtilityAsync(SendUtilityCommand request,
            CancellationToken cancellationToken = default)
        {
            Utility = request;
            return Result();
        }

        public Task<ErrorOr<MessageBridgePublisherResult>> PublishEmailConfirmationAsync(SendEmailConfirmationRequest request,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        private Task<ErrorOr<MessageBridgePublisherResult>> Result()
        {
            Count++;
            if (Timeout)
            {
                throw new TimeoutException();
            }
            return Task.FromResult<ErrorOr<MessageBridgePublisherResult>>(new MessageBridgePublisherResult("id", "c", "tenant"));
        }
    }
}
