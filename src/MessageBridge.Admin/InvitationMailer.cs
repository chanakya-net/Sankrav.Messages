using System.Globalization;
using System.Net;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MessageBridge.Infrastructure.Catalog;
using MimeKit;

namespace MessageBridge.Admin;

internal interface IInvitationMailer
{
    bool Configured { get; }
    Task SendAsync(string email, string link, DateTimeOffset expires, CancellationToken ct);
}

internal sealed class InvitationMailer(IConfiguration configuration, CatalogSettings settings) : IInvitationMailer
{
    private sealed class Relay(string host, int port, SecureSocketOptions security, string sender,
        string? username = null, string? password = null)
    {
        internal string Host => host;
        internal int Port => port;
        internal SecureSocketOptions Security => security;
        internal string Sender => sender;
        internal string? Username => username;
        internal string? Password => password;
    }

    internal Func<SmtpClient> CreateClient { get; init; } = static () => new SmtpClient();

    public bool Configured => PublicOrigin() != null && ReadRelay() != null;

    private string? PublicOrigin()
    {
        var origin = configuration["OperatorIdentity:PublicOrigin"]?.TrimEnd('/');
        return Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
            uri.UserInfo.Length == 0 && uri.GetLeftPart(UriPartial.Authority) == origin ? origin : null;
    }

    private static bool Address(string? address) =>
        address is { Length: > 2 and <= 254 } && !address.Any(char.IsWhiteSpace) && !address.Any(char.IsControl) &&
        MailboxAddress.TryParse(address, out var parsed) && parsed.Address == address && address.Contains('@');

    private Relay? ReadRelay()
    {
        var config = configuration.GetSection("OperatorAccess:Mail");
        var host = config["Host"];
        var sender = config["From"];
        if (!Address(sender) || string.IsNullOrEmpty(host) || Uri.CheckHostName(host) == UriHostNameType.Unknown ||
            !int.TryParse(config["Port"], NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
        {
            return null;
        }
        var username = config["Username"];
        var file = config["PasswordFile"];
        var password = config["Password"];
        if (config["Security"] == "Mailpit")
        {
            return settings.Environment == "local" && settings.Simulation && host == "host.docker.internal" && port == 1125 &&
                string.IsNullOrEmpty(username) && string.IsNullOrEmpty(file) && string.IsNullOrEmpty(password)
                ? new Relay(host, port, SecureSocketOptions.None, sender!) : null;
        }
        if (config["Security"] is not (null or "StartTls" or "SslOnConnect") || string.IsNullOrWhiteSpace(username) ||
            username.Any(char.IsControl) || string.IsNullOrEmpty(file) == string.IsNullOrEmpty(password))
        {
            return null;
        }
        password = string.IsNullOrEmpty(file) ? password : ReadPassword(file);
        if (string.IsNullOrWhiteSpace(password) || password.Length > 4096 || password.Any(char.IsControl))
        {
            return null;
        }
        var tls = config["Security"] == "SslOnConnect" ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls;
        return new Relay(host, port, tls, sender!, username, password);
    }

    private static string? ReadPassword(string file)
    {
        try
        {
            return Path.IsPathFullyQualified(file) && new FileInfo(file).Length is > 0 and <= 4096
                ? File.ReadAllText(file).TrimEnd('\r', '\n') : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private bool ValidLink(string link)
    {
        var origin = PublicOrigin();
        var prefix = origin + "/join#";
        if (origin == null || !link.StartsWith(prefix, StringComparison.Ordinal) || link.Length > prefix.Length + 85)
        {
            return false;
        }
        var parts = link[prefix.Length..].Split('.');
        return parts is [{ Length: 36 }, { Length: 43 }, "mail"] && Guid.TryParseExact(parts[0], "D", out _) &&
            parts[1].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    }

    // SMTP rejections and parser errors can echo recipient addresses, credential material or the message body.
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "Redact all relay failures at this boundary.")]
    public async Task SendAsync(string email, string link, DateTimeOffset expires, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            if (ReadRelay() is not { } relay || !Address(email) || !ValidLink(link) ||
                relay.Security == SecureSocketOptions.None && !email.EndsWith("@sankrav.test", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Invalid invitation mail settings.");
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            using var message = Compose(relay.Sender, email, link, expires);
            using var client = CreateClient();
            await client.ConnectAsync(relay.Host, relay.Port, relay.Security, timeout.Token);
            if (relay.Username != null)
            {
                if (!client.IsSecure)
                {
                    throw new InvalidOperationException("SMTP requires TLS.");
                }
                await client.AuthenticateAsync(relay.Username, relay.Password!, timeout.Token);
            }
            var response = await client.SendAsync(message, timeout.Token);
            if (response.AcceptedRecipients.Count != 1 || response.RejectedRecipients.Count != 0)
            {
                throw new InvalidOperationException("SMTP recipient was not accepted.");
            }
            // DATA acknowledgement is the submission boundary. Dispose closes the connection without
            // introducing a second failure point after the relay has accepted the message.
        }
        catch (Exception)
        {
            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException("Invitation email could not be submitted.");
        }
    }

    private static MimeMessage Compose(string from, string email, string link, DateTimeOffset expires)
    {
        var deadline = expires.ToOffset(TimeSpan.FromMinutes(330)).ToString("d MMMM yyyy, h:mm tt 'IST'", CultureInfo.InvariantCulture);
        var body = new BodyBuilder
        {
            TextBody = $"""
                You’re invited to Sankrav Messaging

                Join as a Template Manager to create and edit WhatsApp templates and submit them for review.
                An Admin decides when to publish a template.

                Accept your invitation
                {link}

                Sign in with your own Sankrav Account or create one. Complete multi-factor authentication (MFA) to continue.

                This single-use link expires on {deadline}. Keep it private. Anyone you forward it to could claim this invitation.
                If you weren’t expecting this invitation, ignore this email.
                """,
            HtmlBody = $"""
                <!doctype html>
                <html lang="en"><body style="margin:0;background:#f2f5f4;color:#183333;font:16px/1.6 Arial,sans-serif">
                <div style="max-width:520px;margin:24px auto;padding:32px;background:white;border-top:5px solid #00685d">
                <strong style="color:#00685d">Sankrav Messaging</strong>
                <h1 style="font-size:26px;line-height:1.25;margin:20px 0 12px">Join as a Template Manager</h1>
                <p>Create and edit WhatsApp templates and submit them for review. An Admin decides when to publish a template.</p>
                <p>Sign in with your own Sankrav Account or create one. Complete multi-factor authentication (MFA) to continue.</p>
                <p style="margin:28px 0"><a href="{WebUtility.HtmlEncode(link)}"
                style="display:inline-block;background:#00685d;color:white;border-radius:8px;padding:12px 22px;
                text-decoration:none;font-weight:bold">Accept invitation</a></p>
                <p><strong>This single-use link expires on {deadline}.</strong><br>
                Keep it private. Anyone you forward it to could claim this invitation.</p>
                <p style="color:#506565;font-size:14px">If you weren’t expecting this invitation, ignore this email.</p>
                </div></body></html>
                """
        };
        var message = new MimeMessage
        {
            Subject = "You’re invited to Sankrav Messaging as a Template Manager",
            Body = body.ToMessageBody()
        };
        message.From.Add(new MailboxAddress("Sankrav Messaging", from));
        message.To.Add(new MailboxAddress("", email));
        message.Headers.Add("Auto-Submitted", "auto-generated");
        return message;
    }
}
