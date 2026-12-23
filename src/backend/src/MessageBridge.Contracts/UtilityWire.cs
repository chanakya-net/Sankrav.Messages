using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Google.Protobuf;

namespace MessageBridge.Contracts.V2;

// Only authenticated ciphertext is serialized by MassTransit, including faults and redeliveries.
public sealed record UtilityEnvelope(byte[] Payload);

public static partial class UtilityWire
{
    public static string Route(string application) => $"utility-v2-{application}";

    public static bool ValidId(string? value) => value != null && Identifier().IsMatch(value);
    public static bool ValidApp(string? value) => value != null && App().IsMatch(value);

    public static string Category(SendUtilityCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return command.HasTemplateCategory ? command.TemplateCategory : "UTILITY";
    }

    public static bool Valid(SendUtilityCommand c, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(c);
        if (!Identity(c) || Category(c) is not ("UTILITY" or "AUTHENTICATION" or "MARKETING") ||
            !ValidId(c.ConsentRef) || !ValidId(c.TransactionRef) || !ValidId(c.TemplateId) || !ValidId(c.LanguageCode) ||
            !Phone().IsMatch(c.PhoneNumber) || (c.HasTemplateRevision && c.TemplateRevision <= 0) ||
            c.RequestedAtUtc == null || c.ExpiresAtUtc == null || c.CalculateSize() > 65536)
        {
            return false;
        }
        try
        {
            var start = c.RequestedAtUtc.ToDateTimeOffset();
            var end = c.ExpiresAtUtc.ToDateTimeOffset();
            return start <= now.AddMinutes(5) && end > now && end > start && end - start <= TimeSpan.FromDays(1)
                && Fields(c.HeaderParameters) && Fields(c.BodyParameters) && DocumentValid(c.Document)
                && c.Buttons.All(b => b.HasIndex && b.Index is >= 0 and < 10 && b.Type is "URL" or "QUICK_REPLY" && Safe(b.Value))
                && c.Buttons.DistinctBy(b => b.Index).Count() == c.Buttons.Count;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static bool Identity(SendUtilityCommand c) =>
        ValidApp(c.ApplicationId) && (c.ApplicationOnly ? c.TenantId.Length == 0 : ValidId(c.TenantId)) &&
        ValidId(c.MessageId) && ValidId(c.CorrelationId);

    private static bool Fields(Google.Protobuf.Collections.RepeatedField<ComponentValue> fields) =>
        fields.All(f => ValidId(f.Name) && Safe(f.Value)) && fields.DistinctBy(f => f.Name).Count() == fields.Count;

    private static bool Safe(string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 1024 &&
        !value.Any(char.IsControl) && !value.Contains("://", StringComparison.Ordinal);

    private static bool DocumentValid(Document? d) => d == null || d.DeliveryMode switch
    {
        "" or "Attachment" or "Image" => ValidId(d.ObjectRef) && !d.HasUrl && (!d.HasFilename || ValidId(d.Filename)),
        "SecureLink" => !d.HasObjectRef && !d.HasFilename && d.Url.Length <= 2048 &&
            Uri.TryCreate(d.Url, UriKind.Absolute, out var uri) && uri.Scheme == "https" &&
            uri.UserInfo.Length == 0 && !uri.Host.Contains(".blob.", StringComparison.OrdinalIgnoreCase) &&
            !d.Url.Contains("sig=", StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    public static UtilityEnvelope Seal(SendUtilityCommand command, string route, string secret)
    {
        ArgumentNullException.ThrowIfNull(command);
        return Protect(command.ToByteArray(), route, secret);
    }

    public static UtilityEnvelope Protect(byte[] plain, string route, string secret)
    {
        ArgumentNullException.ThrowIfNull(plain);
        var buffer = new byte[28 + plain.Length];
        RandomNumberGenerator.Fill(buffer.AsSpan(0, 12));
        using var aes = new AesGcm(Convert.FromBase64String(secret), 16);
        aes.Encrypt(buffer.AsSpan(0, 12), plain, buffer.AsSpan(28), buffer.AsSpan(12, 16), Encoding.UTF8.GetBytes(route));
        return new(buffer);
    }

    public static SendUtilityCommand Open(UtilityEnvelope envelope, string route, string secret)
    {
        return SendUtilityCommand.Parser.ParseFrom(Unprotect(envelope, route, secret));
    }

    public static byte[] Unprotect(UtilityEnvelope envelope, string route, string secret)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        if (envelope.Payload is not { Length: >= 28 and <= 65564 } bytes)
        {
            throw new InvalidDataException("Invalid utility envelope.");
        }
        var plain = new byte[bytes.Length - 28];
        using var aes = new AesGcm(Convert.FromBase64String(secret), 16);
        aes.Decrypt(bytes.AsSpan(0, 12), bytes.AsSpan(28), bytes.AsSpan(12, 16), plain, Encoding.UTF8.GetBytes(route));
        return plain;
    }

    [GeneratedRegex(@"\A[a-zA-Z0-9][a-zA-Z0-9_.:-]{0,127}\z")]
    private static partial Regex Identifier();
    [GeneratedRegex(@"\A[a-z][a-z0-9-]{0,39}\z")]
    private static partial Regex App();
    [GeneratedRegex(@"\A\+[1-9][0-9]{6,14}\z")]
    private static partial Regex Phone();
}
