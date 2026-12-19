using ErrorOr;
using MessageBridge.Infrastructure.Messaging.Consumers;
using MessageBridge.Infrastructure.RateLimiting;
using MessageBridge.Infrastructure.Tenancy;
using Microsoft.Extensions.Options;
using Shouldly;

namespace MessageBridge.Infrastructure.Tests.Messaging;

[Trait("Category", "Unit")]
public sealed class DispatchPolicyTests
{
    [Theory]
    [InlineData("Template.Unsupported", "Wrong type", true)]
    [InlineData("Template.Missing", "UNSUPPORTED locale", true)]
    [InlineData("Network.Timeout", "Unavailable", false)]
    public void Permanent_errors_are_distinct_from_transport_failures(string code, string description, bool rejected)
    {
        ConsumerDispatchFailure.IsRejected([Error.Failure(code, description)]).ShouldBe(rejected);
        ConsumerDispatchFailure.IsRejected([Error.Validation(code, description)]).ShouldBeTrue();
    }

    [Fact]
    public void Diagnostics_handle_missing_details_without_leaking_credentials()
    {
        ConsumerDispatchFailure.CreateException("Send", []).Message.ShouldBe("Application handler failed for Send.");
        ConsumerDispatchFailure.DescribeErrors([Error.Failure("Bad.Input", "")]).ShouldBe("Bad.Input");
        ConsumerDispatchFailure.DescribeExceptions([("Transport", "")]).ShouldBe("Transport");
        var message = ConsumerDispatchFailure.CreateException("Send", [Error.Failure("Bad.Input", "password=private")]);
        message.Message.ShouldNotContain("private");
    }

    [Fact]
    public void Invalid_limits_report_each_failure_at_startup()
    {
        var validator = new ProviderRateLimitOptionsValidator();
        var result = validator.Validate(null, new ProviderRateLimitOptions
        {
            WhatsAppPermitsPerWindow = -1,
            EmailPermitsPerWindow = 0,
            WindowSizeSeconds = 0
        });
        result.Failed.ShouldBeTrue();
        result.Failures!.Count().ShouldBe(3);
        validator.Validate(null, new()).Succeeded.ShouldBeTrue();
        new TenantOptionsValidator().Validate(null, new TenantOptions { AllowedTenantIds = null! }).Failed.ShouldBeTrue();
    }

    [Theory]
    [InlineData(" ", "email", "TenantId.Required")]
    [InlineData("tenant", "", "ProviderType.Required")]
    [InlineData("tenant", "fax", "ProviderType.Unsupported")]
    public async Task Invalid_requests_do_not_consume_a_permit(string tenant, string channel, string code)
    {
        var limiter = new InMemoryProviderRateLimiter(Options.Create(new ProviderRateLimitOptions { EmailPermitsPerWindow = 1 }));
        var result = await limiter.CheckRateLimitAsync(tenant, channel);
        result.FirstError.Type.ShouldBe(ErrorType.Validation);
        result.FirstError.Code.ShouldBe(code);
        (await limiter.CheckRateLimitAsync("tenant", "email")).IsError.ShouldBeFalse();
    }
}
