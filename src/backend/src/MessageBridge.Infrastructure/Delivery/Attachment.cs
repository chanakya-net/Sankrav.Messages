using System.Security.Cryptography;
using Azure;
using Azure.Identity;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using MessageBridge.Infrastructure.Catalog;

namespace MessageBridge.Infrastructure.Delivery;

public static class FileChecks
{
    public static bool Matches(ReadOnlySpan<byte> bytes, string variant, string mime)
    {
        if (variant == "Attachment" && mime == "application/pdf")
        {
            return PdfStructure(bytes);
        }
        return variant == "Image" && mime switch
        {
            "image/png" =>
                bytes.Length > 32 && bytes[0] == 137 && bytes[1..].StartsWith("PNG\r\n\u001a\n"u8) &&
                bytes[^8..].StartsWith("IEND"u8),
            "image/jpeg" => bytes.Length > 32 && bytes[0] == 255 && bytes[1] == 216 && bytes[2] == 255 &&
                bytes[^2] == 255 && bytes[^1] == 217,
            _ => false
        };
    }

    // Reject truncated files and broken cross-reference offsets before any upload.
    // The product scanner remains responsible for full document validation.
    private static bool PdfStructure(ReadOnlySpan<byte> bytes)
    {
        var end = bytes.TrimEnd("\r\n\t "u8);
        if (!end.StartsWith("%PDF-"u8) || !end.EndsWith("%%EOF"u8) || end.IndexOf("/Root"u8) < 0)
        {
            return false;
        }
        var marker = end.LastIndexOf("startxref"u8);
        if (marker < 8)
        {
            return false;
        }
        var offset = end[(marker + 9)..^5].Trim("\r\n\t "u8);
        if (!int.TryParse(offset, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
            out var position) || position < 8 || position >= marker)
        {
            return false;
        }
        var table = end[position..marker];
        if (table.StartsWith("xref"u8))
        {
            return table.IndexOf("trailer"u8) > 0;
        }
        // PDF 1.5+ may use a cross-reference stream instead of a classic table.
        var start = table.IndexOf("stream"u8);
        return start > 0 && table[..start].IndexOf("/XRef"u8) > 0 && table.IndexOf("endstream"u8) > start;
    }

    internal static string? Check(RegisteredFile? file, string variant, string filename, CatalogSettings settings)
    {
        if (file == null || file.Expires <= DateTimeOffset.UtcNow)
        {
            return "DocumentDenied";
        }
        if (!file.Clean || file.Length < 1 || file.Length > settings.Limit(file.Mime) ||
            string.IsNullOrWhiteSpace(file.ETag) || file.ETag == "*" || file.Sha256.Length != 64 ||
            !Contracts.V2.UtilityWire.ValidId(file.Filename) || file.Filename.Contains(':') ||
            (filename.Length > 0 && file.Filename != filename))
        {
            return "DocumentUnsafe";
        }
        return (variant, file.Mime, Path.GetExtension(file.Filename).ToLowerInvariant()) switch
        {
            ("Attachment", "application/pdf", ".pdf") or ("Image", "image/jpeg", ".jpg" or ".jpeg")
                or ("Image", "image/png", ".png") => null,
            _ => "DocumentUnsafe"
        };
    }

    internal static string? Verify(RegisteredFile file, string variant, byte[] data)
    {
        if (data.Length != file.Length ||
            !Convert.ToHexString(SHA256.HashData(data)).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            return "DocumentChanged";
        }
        return Matches(data, variant, file.Mime) ? null : "DocumentUnsafe";
    }
}

public interface IPrivateFiles
{
    Task<byte[]> ReadAsync(RegisteredFile file, CancellationToken token);
}

internal sealed class AzureFiles(CatalogSettings settings) : IPrivateFiles
{
    internal Azure.Core.TokenCredential Credential { get; init; } = new ManagedIdentityCredential(ManagedIdentityId.SystemAssigned);
    internal BlobClientOptions Options { get; init; } = new()
    {
        Diagnostics = { IsLoggingEnabled = false, IsDistributedTracingEnabled = false }
    };

    public async Task<byte[]> ReadAsync(RegisteredFile file, CancellationToken token)
    {
        var binding = settings.Route(file.ApplicationId) ?? throw new CatalogError(403, "DocumentDenied");
        if (!Uri.TryCreate(binding.Container, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            !uri.Host.EndsWith(".blob.core.windows.net", StringComparison.Ordinal) || uri.Segments.Length != 2 ||
            uri.Query.Length != 0 || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || !uri.IsDefaultPort ||
            !Contracts.V2.UtilityWire.ValidId(binding.Prefix))
        {
            throw new CatalogError(403, "DocumentDenied");
        }
        var container = new BlobContainerClient(uri, Credential, Options);
        var path = binding.Managed ? $"{binding.Prefix}/{file.ObjectRef}" : $"{binding.Prefix}/{file.TenantId}/{file.ObjectRef}";
        var blob = container.GetBlobClient(path);
        var response = await blob.DownloadStreamingAsync(new BlobDownloadOptions
        {
            Conditions = new BlobRequestConditions { IfMatch = new ETag(file.ETag) }
        }, token);
        await using var stream = response.Value.Content;
        if (response.Value.Details.ContentLength != file.Length || response.Value.Details.ContentType != file.Mime)
        {
            throw new CatalogError(400, "DocumentChanged");
        }
        var bytes = new byte[file.Length];
        await stream.ReadExactlyAsync(bytes, token);
        return bytes;
    }
}
