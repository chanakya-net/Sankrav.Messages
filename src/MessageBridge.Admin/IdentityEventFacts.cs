using System.Security.Cryptography;
using System.Text.Json;
using Sankrav.Identity.Contracts;

namespace MessageBridge.Admin;

internal sealed record IdentityEventFacts(
    Guid Id, long Position, string Subject, string Type, long Version, string? Reference, string Digest)
{
    public override string ToString() => nameof(IdentityEventFacts);

    internal static IdentityEventFacts? Parse(LifecycleEvent input)
    {
        if (!Guid.TryParse(input.Id, out var id) || id == Guid.Empty || input.Position <= 0 || input.PayloadVersion != 1
            || string.IsNullOrWhiteSpace(input.Sub) || input.Sub.Length > 128 || input.Payload.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        var key = Field(input.Type);
        if (key == null || input.Payload.EnumerateObject().Count() != 1 || !input.Payload.TryGetProperty(key, out var value))
        {
            return null;
        }
        var version = 0L;
        string? reference = null;
        if (key is "sid" or "caseId")
        {
            reference = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            if (string.IsNullOrWhiteSpace(reference) || reference.Length > 128)
            {
                return null;
            }
        }
        else if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out version) || version <= 0)
        {
            return null;
        }
        var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(input)));
        return new(id, input.Position, input.Sub, input.Type, version, reference, digest);
    }

    private static string? Field(string type) => type switch
    {
        "SessionRevoked" => "sid",
        "SecurityRevisionChanged" or "AccountDisabled" or "AccountClosed" or "AccountEnabled" => "revision",
        "ContactChanged" or "VerificationWithdrawn" => "contactVersion",
        "ProfileChanged" => "profileVersion",
        "DeletionReviewRequested" => "caseId",
        _ => null
    };
}
