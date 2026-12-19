using System.Net;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Delivery;
using MessageBridge.Infrastructure.Providers;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace MessageBridge.Infrastructure.Tests.Utility;

public sealed class FileTests
{
    private const string Container = "https://sample.blob.core.windows.net/test";

    [Fact]
    public async Task Azure_request_uses_conditional_read_and_trusted_locator_only()
    {
        using var s = new Scenario();
        await s.SetupAsync(CatalogFixtures.Receipt);
        var input = s.File() with { ETag = "\"original\"" };
        await s.Catalog.RegisterAsync("retail", input);
        var file = await s.Db.Set<RegisteredFile>().SingleAsync();
        s.Binding.Prefix = "safe";
        using var capture = new BlobHandler(s.Pdf);
        using var http = new HttpClient(capture);
        using var transport = new HttpClientTransport(http);
        var azure = new AzureFiles(s.Settings)
        {
            Credential = new Credential(),
            Options = new BlobClientOptions { Transport = transport }
        };
        foreach (var url in new[] { "", "http://example.com", "https://example.com/test", Container + "/more",
            Container + "?sig=test", Container + "#anchor", Container.Replace("sample", "u@sample", StringComparison.Ordinal),
            Container.Replace("net/", "net:8888/", StringComparison.Ordinal) })
        {
            s.Binding.Container = url;
            await Assert.ThrowsAsync<CatalogError>(() => azure.ReadAsync(file, default));
        }
        s.Binding.Container = Container;
        s.Binding.Prefix = "../bad";
        await Assert.ThrowsAsync<CatalogError>(() => azure.ReadAsync(file, default));
        capture.Calls.ShouldBe(0);
        s.Binding.Prefix = "safe";
        (await azure.ReadAsync(file, default)).ShouldBe(s.Pdf);
        capture.Mime = "text/plain";
        await Assert.ThrowsAsync<CatalogError>(() => azure.ReadAsync(file, default));
        capture.Data = [0];
        await Assert.ThrowsAsync<CatalogError>(() => azure.ReadAsync(file, default));
    }

    [Fact]
    public void Reject_truncated_or_misdirected_cross_reference()
    {
        using var scenario = new Scenario();
        var text = System.Text.Encoding.ASCII.GetString(scenario.Pdf);
        var marker = text.LastIndexOf("startxref", StringComparison.Ordinal);
        foreach (var damaged in new[] { text[..^7], text.Replace("trailer", "missing", StringComparison.Ordinal),
            text.Replace("/Root", "/None", StringComparison.Ordinal), text[..marker] + "%%EOF",
            text[..marker] + "startxref\n0\n%%EOF", text[..marker] + "startxref\ninvalid\n%%EOF",
            text[..marker] + "startxref\n99999\n%%EOF", text[..marker] + "startxref\n9\n%%EOF" })
        {
            FileChecks.Matches(System.Text.Encoding.ASCII.GetBytes(damaged), "Attachment", "application/pdf").ShouldBeFalse();
        }
        FileChecks.Matches("%PDF-1.7\n1 0 obj << /Type /XRef /Root 2 0 R >> stream\nendstream\nstartxref\n9\n%%EOF"u8,
            "Attachment", "application/pdf").ShouldBeTrue();
    }

    [Fact]
    public async Task Strict_registration_checks()
    {
        using var s = new Scenario();
        await s.SetupAsync(CatalogFixtures.Receipt);
        var f = s.File();
        FileRegistration[] invalid =
        [
            f with { Tenant = "foreign" }, f with { ObjectRef = "../bad" }, f with { ETag = new string('x', 129) },
            f with { ETag = " " }, f with { ETag = "*" }, f with { Sha256 = "zz" }, f with { Sha256 = "a" },
            f with { Filename = "unsafe:name" }, f with { Filename = "../out" }, f with { Filename = "doc.png" },
            f with { Clean = false }, f with { Length = 0 }, f with { Length = 20_000_000 }, f with { Mime = "image/jpeg" }
        ];
        foreach (var input in invalid)
        {
            await Assert.ThrowsAsync<CatalogError>(() => s.Catalog.RegisterAsync("retail", input));
        }
        await Assert.ThrowsAsync<CatalogError>(() => s.Catalog.RegisterAsync("unknown", f));
        await s.Catalog.RegisterAsync("retail", f);
        foreach (var other in new[] { f with { Sha256 = new string('0', 64) }, f with { Filename = "another.pdf" },
                     f with { Length = 123 }, f with { Expires = f.Expires.AddHours(2) } })
        {
            await Assert.ThrowsAsync<CatalogError>(() => s.Catalog.RegisterAsync("retail", other));
        }
        await s.Catalog.RegisterAsync("retail", f with { ObjectRef = "img1", Filename = "a.png", Mime = "image/png" });
        await s.Catalog.RegisterAsync("retail", f with { ObjectRef = "img2", Filename = "a.jpg", Mime = "image/jpeg" });
    }

    [Fact]
    public void Media_signatures_and_end_markers_are_required()
    {
        var png = new byte[40];
        png[0] = 137;
        "PNG\r\n\u001a\n"u8.CopyTo(png.AsSpan(1));
        "IEND"u8.CopyTo(png.AsSpan(32));
        var jpg = new byte[40];
        jpg[0] = jpg[2] = jpg[^2] = 255;
        jpg[1] = 216;
        jpg[^1] = 217;
        foreach (var (bytes, mime, indexes) in new[]
        {
            (png, "image/png", new[] { 0, 1, 32 }), (jpg, "image/jpeg", new[] { 0, 1, 2, 38, 39 })
        })
        {
            FileChecks.Matches(bytes, "Image", mime).ShouldBeTrue();
            FileChecks.Matches([], "Image", mime).ShouldBeFalse();
            FileChecks.Matches(bytes, "Text", mime).ShouldBeFalse();
            foreach (var i in indexes)
            {
                var copy = bytes.ToArray();
                copy[i] = 0;
                FileChecks.Matches(copy, "Image", mime).ShouldBeFalse();
            }
        }
        FileChecks.Matches(jpg, "Image", "video/mp4").ShouldBeFalse();
        FileChecks.Matches("%PDF-"u8, "Attachment", "application/pdf").ShouldBeFalse();
        FileChecks.Matches("%PDF-startxref"u8, "Attachment", "application/pdf").ShouldBeFalse();
        FileChecks.Matches("%PDF-startxref/Root"u8, "Attachment", "application/pdf").ShouldBeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Media_cleanup_never_sends_a_message(bool simulate)
    {
        using var s = new Scenario(simulate);
        await s.SetupAsync(CatalogFixtures.Receipt);
        await s.Catalog.RegisterAsync("retail", s.File());
        var file = await s.Db.Set<RegisteredFile>().SingleAsync();
        var client = s.Media;
        if (!simulate)
        {
            foreach (var response in new[] { "{}", "{\"id\":\"\"}", "{\"id\":\"not-media\"}" })
            {
                s.Responses.Enqueue(response);
                await Assert.ThrowsAsync<CatalogError>(() => client.UploadAsync(file, s.Pdf, default));
            }
        }
        s.Responses.Enqueue("""{"id":"123"}""");
        var id = await client.UploadAsync(file, s.Pdf, default);
        s.Responses.Enqueue("ok");
        await client.DeleteAsync(id, default);
        s.Requests.Any(x => x.Contains("/messages", StringComparison.Ordinal)).ShouldBeFalse();
        s.Settings.Sender.Mode = WhatsAppMode.Disabled;
        await Assert.ThrowsAsync<CatalogError>(() => client.DeleteAsync(id, default));
    }

    private sealed class Credential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new("synthetic", DateTimeOffset.UtcNow.AddHours(1));

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }

    private sealed class BlobHandler(byte[] data) : HttpMessageHandler
    {
        internal int Calls { get; private set; }
        internal string Mime { get; set; } = "application/pdf";
        internal byte[] Data { get; set; } = data;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            request.RequestUri!.AbsoluteUri.ShouldBe(Container + "/safe/shop-demo/invoice-1");
            request.Headers.IfMatch.Single().Tag.ShouldBe("\"original\"");
            request.Method.ShouldBe(HttpMethod.Get);
            var result = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Data) };
            result.Content.Headers.ContentType = new(Mime);
            result.Content.Headers.ContentLength = Data.Length;
            result.Headers.ETag = new("\"original\"");
            return Task.FromResult(result);
        }
    }
}
