using System.Net;
using Microsoft.AspNetCore.Http;
using Shouldly;

namespace MessageBridge.Admin.Tests;

public sealed class BrowserSecurityCacheTests
{
    [Theory]
    [InlineData("/main-6AR7D75O.js", "public, max-age=31536000, immutable")]
    [InlineData("/chunk-BocRb2Ro.js", "public, max-age=31536000, immutable")]
    [InlineData("/styles-6ETXIMXF.css", "public, max-age=31536000, immutable")]
    [InlineData("/main-config.js", "no-cache, no-store")]
    [InlineData("/chunk-too-long-hash.js", "no-cache, no-store")]
    [InlineData("/fonts/ibm-plex-sans-400.woff2", "public, max-age=604800")]
    [InlineData("/brand/logo.svg", "public, max-age=604800")]
    [InlineData("/icons/icon-192x192.png", "public, max-age=604800")]
    [InlineData("/sankrav-theme-startup.v1.js", "no-cache, no-store")]
    [InlineData("/index.html", "no-cache, no-store")]
    [InlineData("/v1/session", "no-cache, no-store")]
    public void Static_cache_control_matches_asset_immutability_policy(string path, string expected)
    {
        BrowserSecurity.StaticCacheControl(new PathString(path)).ShouldBe(expected);
    }

    [Fact]
    public async Task Host_applies_expected_cache_control_headers_across_routes_and_static_assets()
    {
        await using var host = new AdminHost();
        using var client = host.Browser();

        var html = await client.GetAsync("/overview");
        html.StatusCode.ShouldBe(HttpStatusCode.OK);
        var htmlCache = html.Headers.CacheControl.ShouldNotBeNull();
        htmlCache.NoStore.ShouldBeTrue();
        htmlCache.NoCache.ShouldBeTrue();

        var startup = await client.GetAsync("/sankrav-theme-startup.v1.js");
        startup.StatusCode.ShouldBe(HttpStatusCode.OK);
        var startupCache = startup.Headers.CacheControl.ShouldNotBeNull();
        startupCache.NoStore.ShouldBeTrue();

        var api = await client.GetAsync("/v1/session");
        var apiCache = api.Headers.CacheControl.ShouldNotBeNull();
        apiCache.NoStore.ShouldBeTrue();

        var missing = await client.GetAsync("/main-ABCD1234.js");
        missing.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        var missingCache = missing.Headers.CacheControl.ShouldNotBeNull();
        missingCache.NoStore.ShouldBeTrue();

        var logo = await client.GetAsync("/brand/logo.svg");
        logo.StatusCode.ShouldBe(HttpStatusCode.OK);
        var logoCache = logo.Headers.CacheControl.ShouldNotBeNull();
        logoCache.Public.ShouldBeTrue();
        logoCache.MaxAge.ShouldBe(TimeSpan.FromDays(7));

        var webRoot = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "../../../../../src/MessageBridge.Admin/wwwroot"));
        var mainBundle = Directory.GetFiles(webRoot, "main-*.js").Select(Path.GetFileName).FirstOrDefault();
        mainBundle.ShouldNotBeNullOrWhiteSpace();
        var bundle = await client.GetAsync("/" + mainBundle);
        bundle.StatusCode.ShouldBe(HttpStatusCode.OK);
        var bundleCache = bundle.Headers.CacheControl.ShouldNotBeNull();
        bundleCache.Public.ShouldBeTrue();
        bundleCache.MaxAge.ShouldBe(TimeSpan.FromDays(365));
        bundleCache.Extensions.Any(e => e.Name == "immutable").ShouldBeTrue();
    }
}
