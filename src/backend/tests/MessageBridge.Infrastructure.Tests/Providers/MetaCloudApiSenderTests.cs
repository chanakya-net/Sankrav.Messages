using System.Net;
using MessageBridge.Application.Providers;
using MessageBridge.Infrastructure.Providers;
using Microsoft.Extensions.Options;
using Shouldly;

namespace MessageBridge.Infrastructure.Tests.Providers;

// Live approval tests temporarily set the process-wide release identifier.
[CollectionDefinition(nameof(LiveReleaseCollection), DisableParallelization = true)]
public sealed class LiveReleaseCollection;

[Collection(nameof(LiveReleaseCollection))]
public sealed class MetaCloudApiSenderTests : IDisposable
{
    private readonly WhatsAppOptions _settings = new()
    {
        Mode = WhatsAppMode.MetaTest,
        GraphVersion = "v25.0",
        WabaId = "456789",
        PhoneNumberId = "123456",
        AllowedTestSenderId = "123456",
        AllowedTestRecipient = "+14155552671",
        TokenEnvironmentVariable = Guid.NewGuid().ToString("N"),
        DigestKeyEnvironmentVariable = Guid.NewGuid().ToString("N")
    };
    private readonly WhatsAppMessage _message = new("id", "+14155552671", "hello_world", "en-US",
        null, "corr", DateTimeOffset.UtcNow, Guid.NewGuid());
    private readonly string _token;
    private readonly string _key;

    public MetaCloudApiSenderTests()
    {
        _token = _settings.TokenEnvironmentVariable;
        _key = _settings.DigestKeyEnvironmentVariable;
        Environment.SetEnvironmentVariable(_token, new string('x', 40));
        Environment.SetEnvironmentVariable(_key, new string('y', 40));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(_token, null);
        Environment.SetEnvironmentVariable(_key, null);
    }

    [Fact]
    public void Startup_requires_all_test_settings_and_locks_live_mode()
    {
        var validator = new WhatsAppOptionsValidator();
        validator.Validate(null, new()).Succeeded.ShouldBeTrue();
        validator.Validate(null, new() { Mode = WhatsAppMode.Simulated }).Succeeded.ShouldBeTrue();
        validator.Validate(null, new() { Mode = WhatsAppMode.MetaLive }).Failed.ShouldBeTrue();
        validator.Validate(null, _settings).Succeeded.ShouldBeTrue();
        foreach (var property in typeof(WhatsAppOptions).GetProperties().Where(p => p.PropertyType == typeof(string)))
        {
            var saved = property.GetValue(_settings);
            property.SetValue(_settings, "");
            validator.Validate(null, _settings).Failed.ShouldBeTrue(property.Name);
            property.SetValue(_settings, saved);
        }
        foreach (var timeout in new[] { 0, 61 })
        {
            _settings.TimeoutSeconds = timeout;
            validator.Validate(null, _settings).Failed.ShouldBeTrue();
        }
        _settings.TimeoutSeconds = 15;
        Environment.SetEnvironmentVariable(_key, _settings.Token);
        validator.Validate(null, _settings).Failed.ShouldBeTrue();
        Environment.SetEnvironmentVariable(_key, null);
        validator.Validate(null, _settings).Failed.ShouldBeTrue();
        Environment.SetEnvironmentVariable(_token, new string(' ', 40));
        validator.Validate(null, _settings).Failed.ShouldBeTrue();
        Environment.SetEnvironmentVariable(_token, null);
        validator.Validate(null, _settings).Failed.ShouldBeTrue();
    }

    [Fact]
    public async Task Test_order_requires_exact_synthetic_parameters()
    {
        using var handler = new FakeHttp(200, """{"messages":[{"id":"opaque"}]}""");
        using var client = new HttpClient(handler);
        var sender = new MetaCloudApiSender(client, Options.Create(_settings));
        var order = _message with { TemplateName = "jaspers_market_order_confirmation_v1" };
        var fields = new Dictionary<string, string> { ["3"] = "Dec 18, 2026", ["2"] = "123456", ["1"] = "John Doe" };
        (await sender.SendAsync(order, "test")).Outcome.ShouldBe(WhatsAppOutcome.Blocked);
        foreach (var invalid in new[]
        {
            new Dictionary<string, string>(fields) { ["1"] = "other" },
            new Dictionary<string, string>(fields) { ["2"] = "other" },
            new Dictionary<string, string>(fields) { ["3"] = "other" },
            new Dictionary<string, string>(fields) { ["4"] = "extra" }
        })
        {
            (await sender.SendAsync(order with { TemplateParameters = invalid }, "test"))
                .Outcome.ShouldBe(WhatsAppOutcome.Blocked);
        }

        handler.Count.ShouldBe(0);
        (await sender.SendAsync(order with { TemplateParameters = fields }, "test"))
            .Outcome.ShouldBe(WhatsAppOutcome.Accepted);
        handler.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Disallowed_requests_never_touch_network()
    {
        using var handler = new FakeHttp(200, "{}");
        using var client = new HttpClient(handler);
        var sender = new MetaCloudApiSender(client, Options.Create(_settings));
        foreach (var message in new[]
        {
            _message with { RecipientPhoneNumber = "+14155552672" },
            _message with { TemplateName = "other" },
            _message with { TemplateLanguage = "en_US" },
            _message with { TemplateParameters = new Dictionary<string, string> { ["body"] = "x" } },
            _message with { CallbackReference = Guid.Empty },
            _message with { RequestedAtUtc = DateTimeOffset.UtcNow.AddDays(-2) },
            _message with { RequestedAtUtc = DateTimeOffset.UtcNow.AddDays(1) }
        })
        {
            (await sender.SendAsync(message, "test")).Outcome.ShouldBe(WhatsAppOutcome.Blocked);
        }

        _settings.GraphVersion = "bad";
        (await sender.SendAsync(_message, "test")).Outcome.ShouldBe(WhatsAppOutcome.Blocked);
        _settings.AllowedTestSenderId = "other";
        (await sender.SendAsync(_message, "test")).Outcome.ShouldBe(WhatsAppOutcome.Blocked);
        _settings.Mode = WhatsAppMode.Disabled;
        (await sender.SendAsync(_message, "test")).Outcome.ShouldBe(WhatsAppOutcome.Blocked);
        _settings.Mode = WhatsAppMode.Simulated;
        (await sender.SendAsync(_message, "test")).Outcome.ShouldBe(WhatsAppOutcome.Simulated);
        handler.Count.ShouldBe(0);
    }

    [Theory]
    [InlineData(200, """{"messages":[{"id":"opaque"}]}""", WhatsAppOutcome.Accepted)]
    [InlineData(200, """{"messages":[{"id":"  "}]}""", WhatsAppOutcome.Held)]
    [InlineData(200, """{"messages":[{}]}""", WhatsAppOutcome.Held)]
    [InlineData(200, """{"messages":[]}""", WhatsAppOutcome.Held)]
    [InlineData(200, "{}", WhatsAppOutcome.Held)]
    [InlineData(200, "invalid", WhatsAppOutcome.Held)]
    [InlineData(400, """{"error":{"code":1,"error_subcode":2,"fbtrace_id":"ref","message":"private"}}""", WhatsAppOutcome.Rejected)]
    [InlineData(400, """{"error":{"fbtrace_id":"private!"}}""", WhatsAppOutcome.Held)]
    [InlineData(408, """{"error":{"code":1}}""", WhatsAppOutcome.Held)]
    [InlineData(503, """{"error":{"code":2,"fbtrace_id":false}}""", WhatsAppOutcome.Held)]
    [InlineData(302, "{}", WhatsAppOutcome.Held)]
    [InlineData(0, "timeout", WhatsAppOutcome.Held)]
    [InlineData(-1, "network", WhatsAppOutcome.Held)]
    public async Task One_post_returns_sanitized_outcome(int status, string body, WhatsAppOutcome outcome)
    {
        using var http = new FakeHttp(status, body);
        using var client = new HttpClient(http);
        var sender = new MetaCloudApiSender(client, Options.Create(_settings));
        var receipt = await sender.SendAsync(_message, "test");
        receipt.Outcome.ShouldBe(outcome);
        receipt.ToString().ShouldNotContain("private");
        http.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Direct_submission_enforces_mode_recipient_and_sender_configuration()
    {
        using var handler = new FakeHttp(200, "{}");
        using var client = new HttpClient(handler);
        var sender = new MetaCloudApiSender(client, Options.Create(_settings));
        var template = new { name = "receipt" };
        _settings.Mode = WhatsAppMode.Simulated;
        (await sender.SubmitAsync(_message, template, default)).Outcome.ShouldBe(WhatsAppOutcome.Simulated);
        _settings.Mode = WhatsAppMode.Disabled;
        (await sender.SubmitAsync(_message, template, default)).Outcome.ShouldBe(WhatsAppOutcome.Blocked);
        _settings.Mode = WhatsAppMode.MetaTest;
        var other = _message with { RecipientPhoneNumber = "+14155552672" };
        (await sender.SubmitAsync(other, template, default)).Outcome.ShouldBe(WhatsAppOutcome.Blocked);
        _settings.TimeoutSeconds = 0;
        (await sender.SubmitAsync(_message, template, default)).Outcome.ShouldBe(WhatsAppOutcome.Blocked);
        handler.Count.ShouldBe(0);
    }

    [Fact]
    public async Task Real_dev_requires_a_governed_application_and_the_exact_authorized_message()
    {
        using var handler = new FakeHttp(200, """{"messages":[{"id":"accepted-id"}]}""");
        using var client = new HttpClient(handler);
        var sender = new MetaCloudApiSender(client, Options.Create(_settings));
        _settings.Mode = WhatsAppMode.MetaDev;
        _settings.AllowedTestRecipient = "";
        _settings.AllowedTestSenderId = "";
        _settings.DevApplications = ["retail", "sankrav-garage"];
        var settings = new Infrastructure.Catalog.CatalogSettings { Sender = _settings, Environment = "dev" };
        var c = new Contracts.V2.SendUtilityCommand
        {
            ApplicationId = "retail",
            ApplicationOnly = true,
            MessageId = _message.MessageId,
            PhoneNumber = _message.RecipientPhoneNumber,
            ConsentRef = "consent",
            TransactionRef = "invoice",
            TemplateRevision = 1
        };
        var revision = Guid.NewGuid();
        object template = new { name = "receipt" };
        LivePolicy.Allowed(settings, c, revision).ShouldBeFalse();
        settings.Rules.Enabled = true;
        LivePolicy.Allowed(settings, c, revision).ShouldBeTrue();
        var approved = LivePolicy.AfterAuthorization(settings, c, _message, template);
        (await sender.SendAsync(_message, "test")).Outcome.ShouldBe(WhatsAppOutcome.Blocked);
        (await sender.SubmitAsync(_message, template, default)).Outcome.ShouldBe(WhatsAppOutcome.Blocked);
        var other = _message with { RecipientPhoneNumber = "+14155552672" };
        (await sender.SubmitAsync(other, approved, default)).Outcome.ShouldBe(WhatsAppOutcome.Blocked);
        handler.Count.ShouldBe(0);
        (await sender.SubmitAsync(_message, approved, default)).Outcome.ShouldBe(WhatsAppOutcome.Accepted);
        c.PhoneNumber = other.RecipientPhoneNumber;
        c.ApplicationId = "sankrav-garage";
        LivePolicy.Allowed(settings, c, revision).ShouldBeTrue();
        var second = LivePolicy.AfterAuthorization(settings, c, other, template);
        (await sender.SubmitAsync(other, second, default)).Outcome.ShouldBe(WhatsAppOutcome.Accepted);
        handler.Count.ShouldBe(2);
        c.ApplicationId = "unapproved";
        LivePolicy.Allowed(settings, c, revision).ShouldBeFalse();
        c.ApplicationId = "retail";
        c.ConsentRef = "";
        LivePolicy.Allowed(settings, c, revision).ShouldBeFalse();
        c.ConsentRef = "grant";
        settings.Environment = "production";
        LivePolicy.Allowed(settings, c, revision).ShouldBeFalse();
    }

    [Fact]
    public async Task Live_submission_requires_open_release_credentials_callback_and_current_message_approval()
    {
        using var handler = new FakeHttp(200, """{"messages":[{"id":"receipt-id"}]}""");
        using var client = new HttpClient(handler);
        var sender = new MetaCloudApiSender(client, Options.Create(_settings));
        var template = new { name = "receipt" };
        _settings.Mode = WhatsAppMode.MetaLive;
        _settings.AllowedTestRecipient = "";
        _settings.AllowedTestSenderId = "";
        var live = _settings.Live;
        live.Enabled = true;
        live.Account = _settings.WabaId;
        live.Sender = _settings.PhoneNumberId;
        live.Release = Guid.NewGuid().ToString("N");
        var approval = new LiveApproval("retail", "shop", Guid.NewGuid(), "consent", _message.MessageId,
            DateTimeOffset.UtcNow.AddMinutes(30));
        live.Approvals = [approval];
        const string variable = "MESSAGEBRIDGE_LIVE_RELEASE";
        var original = Environment.GetEnvironmentVariable(variable);
        try
        {
            (await sender.SubmitAsync(_message, template, default)).Outcome.ShouldBe(WhatsAppOutcome.Blocked);
            Environment.SetEnvironmentVariable(variable, live.Release);
            _settings.TokenEnvironmentVariable = "";
            (await sender.SubmitAsync(_message, template, default)).Outcome.ShouldBe(WhatsAppOutcome.Blocked);
            _settings.TokenEnvironmentVariable = _token;
            var missingCallback = _message with { CallbackReference = Guid.Empty };
            (await sender.SubmitAsync(missingCallback, template, default)).Outcome.ShouldBe(WhatsAppOutcome.Blocked);
            live.Approvals = [approval with { MessageId = "other" }, approval with { Until = DateTimeOffset.UtcNow.AddMinutes(-1) }];
            (await sender.SubmitAsync(_message, template, default)).Outcome.ShouldBe(WhatsAppOutcome.Blocked);
            handler.Count.ShouldBe(0);
            live.Approvals = [approval];
            var receipt = await sender.SubmitAsync(_message, template, default);
            receipt.Outcome.ShouldBe(WhatsAppOutcome.Accepted);
            receipt.ProviderId.ShouldBe("receipt-id");
            handler.Count.ShouldBe(1);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, original);
        }
    }

    private sealed class FakeHttp(int status, string body) : HttpMessageHandler
    {
        public int Count { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Count++;
            if (status == 0)
            {
                throw new TaskCanceledException();
            }

            if (status < 0)
            {
                throw new HttpRequestException();
            }

            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body) });
        }
    }
}
