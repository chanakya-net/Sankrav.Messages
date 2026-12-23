using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace MessageBridge.Admin.Tests;

public sealed class PolicyCatalogTests
{
    [Fact]
    public async Task Runtime_operator_routes_have_exactly_one_explicit_policy_each()
    {
        await using var host = new AdminHost();
        using var browser = host.Browser(false);
        _ = await browser.GetAsync("/auth/start");
        var routes = host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(route => (route.RoutePattern.RawText ?? "").TrimStart('/').StartsWith("v1/", StringComparison.Ordinal))
            .SelectMany(route => (route.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? [])
                .Select(method => new { Method = method, Pattern = route.RoutePattern.RawText! })).ToArray();

        routes.Length.ShouldBeGreaterThan(40);
        foreach (var route in routes)
        {
            OperationPolicyCatalog.Classify(route.Method, route.Pattern).ShouldNotBeNull();
        }
        foreach (var entry in OperationPolicyCatalog.Entries)
        {
            routes.Count(route => route.Method == entry.Method && route.Pattern.Trim('/') == entry.Pattern.Trim('/')).ShouldBe(1);
        }
    }

    [Theory]
    [InlineData("GET", "/v1/templates?locale=en-IN", "CachedRead")]
    [InlineData("GET", "/v1/deliveries", "CachedRead")]
    [InlineData("GET", "/v1/usage?from=2026-01-01", "CachedRead")]
    [InlineData("POST", "/v1/template-revisions/aaaaaaaa-bbbb-cccc-dddd-000000000001/sync", "Online")]
    [InlineData("GET", "/v1/provider-templates?name=example", "Online")]
    [InlineData("POST", "/v1/applications/retail/register", "FreshProof")]
    [InlineData("GET", "/v1/messages/export?cursor=synthetic", "FreshProof")]
    [InlineData("GET", "/v1/messages/aaaaaaaa-bbbb-cccc-dddd-000000000001", "FreshProof")]
    [InlineData("GET", "/v1/template-revisions/aaaaaaaa-bbbb-cccc-dddd-000000000001", "Online")]
    [InlineData("GET", "/v1/template-revisions/aaaaaaaa-bbbb-cccc-dddd-000000000001/impact", "Online")]
    [InlineData("POST", "/v1/template-revisions/aaaaaaaa-bbbb-cccc-dddd-000000000001/submit", "FreshProof")]
    [InlineData("GET", "/v1/template-revisions/aaaaaaaa-bbbb-cccc-dddd-000000000001/history", "FreshProof")]
    [InlineData("POST", "/v1/statements/42/release", "FreshProof")]
    public void Concrete_operation_resolves_to_expected_policy(string method, string target, string kind) =>
        OperationPolicyCatalog.Resolve(method, target)?.Kind.ToString().ShouldBe(kind);

    [Theory]
    [InlineData("GET", "/v1/messages/not-a-guid")]
    [InlineData("GET", "/v1/messages/aaaaaaaa-bbbb-cccc-dddd-000000000001/extra")]
    [InlineData("GET", "/v1/unclassified")]
    [InlineData("DELETE", "/v1/templates")]
    [InlineData("POST", "/v1/statements/not-a-long/release")]
    [InlineData("POST", "/product/contact")]
    [InlineData("GET", "https://another.test/v1/messages/export")]
    [InlineData("GET", "/v1/messages/export#fragment")]
    public void Unclassified_or_invalid_routes_are_not_authorized(string method, string target) =>
        OperationPolicyCatalog.Resolve(method, target).ShouldBeNull();
}
