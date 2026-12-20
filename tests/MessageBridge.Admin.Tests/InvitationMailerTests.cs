using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using MailKit.Net.Smtp;
using MailKit.Security;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Providers;
using Microsoft.Extensions.Configuration;
using MimeKit;

namespace MessageBridge.Admin.Tests;

public sealed class InvitationMailerTests
{
    private const string Origin = "https://messages.example.test:5187";
    private const string Recipient = "ravi@sankrav.test";
    private const string Password = "test-only-relay-password";
    private const string Prefix = "OperatorAccess:Mail:";
    private static readonly DateTimeOffset Expiry = new(2026, 12, 20, 0, 30, 0, TimeSpan.Zero);
    private static readonly string Link = $"{Origin}/join#{Guid.NewGuid():D}.{new string('a', 43)}.mail";

    private static IConfiguration Config(bool local) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OperatorIdentity:PublicOrigin"] = Origin,
            [Prefix + "Security"] = local ? "Mailpit" : "SslOnConnect",
            [Prefix + "Host"] = local ? "host.docker.internal" : "relay.example.test",
            [Prefix + "Port"] = local ? "1125" : "465",
            [Prefix + "Username"] = local ? null : "test-user",
            [Prefix + "Password"] = local ? null : Password,
            [Prefix + "From"] = "messages@example.test"
        }).Build();

    private static CatalogSettings Simulation() => new() { Sender = new() { Mode = WhatsAppMode.Simulated } };

    [Theory]
    [InlineData(true, "Host", "localhost")]
    [InlineData(true, "Host", "host.docker.internal.attacker.test")]
    [InlineData(true, "Port", "1025")]
    [InlineData(true, "Username", "user")]
    [InlineData(true, "Password", Password)]
    [InlineData(true, "PasswordFile", "/tmp/no-secret")]
    [InlineData(false, "Security", "None")]
    [InlineData(false, "Security", "StartTlsWhenAvailable")]
    [InlineData(false, "Security", "Auto")]
    [InlineData(false, "Port", "0")]
    [InlineData(false, "Port", "65536")]
    [InlineData(false, "Username", "")]
    [InlineData(false, "Password", " ")]
    [InlineData(false, "PasswordFile", "/tmp/no-secret")]
    [InlineData(false, "Host", "smtp://relay.example.test")]
    [InlineData(false, "From", "messages@example.test\r\nBcc:other@example.test")]
    public void Rejects_invalid_or_ambiguous_configuration(bool local, string field, string value)
    {
        var cfg = Config(local);
        cfg[Prefix + field] = value;
        Assert.False(new InvitationMailer(cfg, Simulation()).Configured);
    }

    [Fact]
    public void Mailpit_is_only_for_local_simulation()
    {
        var settings = Simulation();
        var smtp = new InvitationMailer(Config(true), settings);
        Assert.True(smtp.Configured);
        settings.Sender.Mode = WhatsAppMode.MetaTest;
        Assert.False(smtp.Configured);
        settings.Sender.Mode = WhatsAppMode.Simulated;
        settings.Environment = "production";
        Assert.False(smtp.Configured);
        Assert.True(new InvitationMailer(Config(false), settings).Configured);
    }

    [Fact]
    public async Task Unsafe_recipient_or_join_url_never_reaches_transport()
    {
        var opened = false;
        var mailer = new InvitationMailer(Config(true), Simulation())
        {
            CreateClient = () =>
            {
                opened = true;
                throw new InvalidOperationException();
            }
        };
        foreach (var address in new[] { "one@sankrav.test,two@sankrav.test", "a\r\nBcc:b@sankrav.test", "invalid", "user@external.test" })
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => mailer.SendAsync(address, Link, Expiry, default));
        }
        foreach (var badLink in new[] { "https://foreign.example.test" + Link[Origin.Length..], Link + "?x=1", Link[..^5], Link + "\n" })
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => mailer.SendAsync(Recipient, badLink, Expiry, default));
        }
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => mailer.SendAsync(Recipient, Link, Expiry, cancellation.Token));
        Assert.False(opened);
    }

    [Fact]
    public async Task Local_smtp_receives_one_private_multipart_invitation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var capture = CaptureAsync(listener, timeout.Token);
        var smtp = new InvitationMailer(Config(true), Simulation()) { CreateClient = () => new LocalClient(listener) };
        await smtp.SendAsync(Recipient, Link, Expiry, timeout.Token);
        using var message = await capture;
        Assert.NotNull(message);
        Assert.Equal("multipart/alternative", message.Body!.ContentType.MimeType);
        Assert.Equal(Recipient, Assert.Single(message.To.Mailboxes).Address);
        Assert.Equal("messages@example.test", Assert.Single(message.From.Mailboxes).Address);
        Assert.Empty(message.Bcc);
        Assert.Empty(message.Cc);
        Assert.DoesNotContain(Link, message.Subject);
        foreach (var body in new[] { message.TextBody!, message.HtmlBody! })
        {
            Assert.Equal(2, body.Split(Link, StringSplitOptions.None).Length);
            Assert.Contains("Template Manager", body);
            Assert.Contains("MFA", body);
            Assert.Contains("20 December 2026, 6:00 AM IST", body);
            Assert.DoesNotContain("activation code", body, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Smtp_rejection_omits_provider_response_addresses_and_link()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var capture = CaptureAsync(listener, timeout.Token, reject: true);
        var smtp = new InvitationMailer(Config(true), Simulation()) { CreateClient = () => new LocalClient(listener) };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => smtp.SendAsync(Recipient, Link, Expiry, timeout.Token));
        using var sent = await capture;
        Assert.NotNull(sent);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain(Recipient, error.ToString());
        Assert.DoesNotContain(Link, error.ToString());
        Assert.DoesNotContain(Password, error.ToString());
    }

    [Fact]
    public async Task Default_transport_requires_starttls_before_sending_any_credentials()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var cfg = Config(false);
        cfg[Prefix + "Security"] = null;
        var capture = CaptureAsync(listener, timeout.Token, requireDisconnect: true);
        var smtp = new InvitationMailer(cfg, Simulation()) { CreateClient = () => new LocalClient(listener) };
        Assert.True(smtp.Configured);
        await Assert.ThrowsAsync<InvalidOperationException>(() => smtp.SendAsync(Recipient, Link, Expiry, timeout.Token));
        Assert.Null(await capture);
    }

    [Fact]
    public async Task Authenticated_tls_reads_the_mounted_secret_and_fails_closed_if_removed()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=relay.example.test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(5));
        var cfg = Config(false);
        var file = Path.GetTempFileName();
        cfg[Prefix + "Password"] = null;
        cfg[Prefix + "PasswordFile"] = file;
        var smtp = new InvitationMailer(cfg, Simulation())
        {
            CreateClient = () => new LocalClient(listener)
            {
                ServerCertificateValidationCallback = (_, actual, _, _) => cert.Equals(actual)
            }
        };
        try
        {
            Assert.False(smtp.Configured);
            await File.WriteAllTextAsync(file, Password + "\n", timeout.Token);
            Assert.True(smtp.Configured);
            var capture = CaptureAsync(listener, timeout.Token, cert);
            await smtp.SendAsync(Recipient, Link, Expiry, timeout.Token);
            using var message = await capture;
            Assert.NotNull(message);
            Assert.Contains(Link, message.TextBody);
        }
        finally
        {
            File.Delete(file);
        }
        Assert.False(smtp.Configured);
    }

    // Keep MailKit's SMTP parser and TLS/authentication pipeline intact. Only replace DNS and socket routing.
    private sealed class LocalClient(TcpListener listener) : SmtpClient
    {
        public override Task ConnectAsync(string host, int port, SecureSocketOptions options,
            CancellationToken cancellationToken = default) =>
            base.ConnectAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, options, cancellationToken);
    }

    private static async Task<MimeMessage?> CaptureAsync(TcpListener listener, CancellationToken ct,
        X509Certificate2? cert = null, bool reject = false, bool requireDisconnect = false)
    {
        using var client = await listener.AcceptTcpClientAsync(ct);
        using var socket = client.GetStream();
        using var tls = cert == null ? null : new SslStream(socket);
        if (tls != null)
        {
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert }, ct);
        }
        Stream stream = tls ?? (Stream)socket;
        using var input = new StreamReader(stream, Encoding.UTF8);
        using var output = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\r\n" };
        await output.WriteLineAsync("220 synthetic.example.test ESMTP");
        Assert.StartsWith("EHLO ", await input.ReadLineAsync(ct));
        await output.WriteLineAsync("250-synthetic.example.test\r\n250 AUTH PLAIN");
        if (requireDisconnect)
        {
            Assert.Null(await input.ReadLineAsync(ct));
            return null;
        }
        if (tls != null)
        {
            var payload = Convert.ToBase64String(Encoding.ASCII.GetBytes("\0test-user\0" + Password));
            Assert.Equal("AUTH PLAIN " + payload, await input.ReadLineAsync(ct));
            await output.WriteLineAsync("235 2.7.0 authenticated");
        }
        Assert.StartsWith("MAIL FROM:<messages@example.test>", await input.ReadLineAsync(ct));
        await output.WriteLineAsync("250 sender accepted");
        Assert.Equal($"RCPT TO:<{Recipient}>", await input.ReadLineAsync(ct));
        await output.WriteLineAsync("250 recipient accepted");
        Assert.Equal("DATA", await input.ReadLineAsync(ct));
        await output.WriteLineAsync("354 continue");
        var content = new StringBuilder();
        while (await input.ReadLineAsync(ct) is { } line && line != ".")
        {
            content.AppendLine(line);
        }
        await output.WriteLineAsync(reject ? $"550 {Recipient} {Link} {Password}" : "250 queued");
        using var data = new MemoryStream(Encoding.UTF8.GetBytes(content.ToString()));
        return await MimeMessage.LoadAsync(data, ct);
    }
}
