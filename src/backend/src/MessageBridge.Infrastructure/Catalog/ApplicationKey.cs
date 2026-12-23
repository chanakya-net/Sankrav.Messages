using System.Security.Cryptography;
using System.Text;
using Azure.Identity;
using Azure.Security.KeyVault.Keys.Cryptography;
using Microsoft.Extensions.Configuration;

namespace MessageBridge.Infrastructure.Catalog;

// Only ciphertext and verifiers are persistent. The one-time handoff never goes in an entity.
public sealed class ApplicationKey
{
    public required string Scope { get; init; }
    public required string ApplicationId { get; init; }
    public int Version { get; init; }
    public required string Master { get; init; }
    public required byte[] Wrapped { get; set; }
    public required string BrokerUser { get; init; }
    public required string BrokerHash { get; init; }
    public required string ReadHash { get; init; }
    public required string ControlHash { get; init; }
    public DateTimeOffset Created { get; init; }
    public DateTimeOffset? Until { get; set; }
    public bool Revoked { get; set; }
    public bool Removed { get; set; }
    public DateTimeOffset? Ready { get; set; }
    public string? Issue { get; set; }

    public bool Active(DateTimeOffset now) => !Revoked && (Until == null || Until > now);
    internal byte[] Context() => SHA256.HashData(Encoding.UTF8.GetBytes($"{Scope}/{ApplicationId}/{Version}/{BrokerUser}"));
    public static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    // RabbitMQ management API password_hash format for rabbit_password_hashing_sha256.
    internal static string PasswordHash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(4);
        return Convert.ToBase64String([.. salt, .. SHA256.HashData(salt.Concat(Encoding.UTF8.GetBytes(password)).ToArray())]);
    }
}

public interface IApplicationProtector
{
    string Master { get; }
    Task<byte[]> WrapAsync(byte[] material, CancellationToken ct);
    Task<byte[]> UnwrapAsync(string master, byte[] ciphertext, CancellationToken ct);
}

internal sealed class VaultProtector(IConfiguration config) : IApplicationProtector
{
    public string Master { get; } = config["Applications:VaultKey"]!;
    private readonly ManagedIdentityCredential _identity = new(ManagedIdentityId.SystemAssigned);
    private CryptographyClient Client(string master)
    {
        // Never follow a key URL supplied by a database row to another vault or key.
        var selected = new Uri(master);
        var configured = new Uri(Master);
        if (selected.Scheme != "https" || configured.Scheme != "https" ||
            !selected.Host.EndsWith(".vault.azure.net", StringComparison.OrdinalIgnoreCase) ||
            selected.Segments.Length != 4 || selected.Segments[1] != "keys/" ||
            selected.Segments[3].Length != 32 || !selected.Segments[3].All(char.IsAsciiHexDigit) ||
            selected.Query.Length != 0 || selected.Fragment.Length != 0 || selected.UserInfo.Length != 0 ||
            new Uri(selected, ".") != new Uri(configured, "."))
        {
            throw new InvalidOperationException("Configure a versioned Azure Key Vault key URI.");
        }
        return new CryptographyClient(selected, _identity);
    }

    public async Task<byte[]> WrapAsync(byte[] material, CancellationToken ct) =>
        (await Client(Master).WrapKeyAsync(KeyWrapAlgorithm.RsaOaep256, material, ct)).EncryptedKey;
    public async Task<byte[]> UnwrapAsync(string master, byte[] ciphertext, CancellationToken ct) =>
        (await Client(master).UnwrapKeyAsync(KeyWrapAlgorithm.RsaOaep256, ciphertext, ct)).Key;
}

// Local simulation and isolated MetaTest only. The Worker owns the volume, Admin mounts it read-only.
internal sealed class LocalProtector(string file, bool create) : IApplicationProtector
{
    private readonly Lazy<byte[]> _key = new(() =>
    {
        if (create && !File.Exists(file))
        {
            var temp = file + "." + Guid.NewGuid().ToString("N");
            try
            {
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
                if (!OperatingSystem.IsWindows())
                {
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                }
                using (var stream = new FileStream(temp, options))
                {
                    stream.Write(RandomNumberGenerator.GetBytes(32));
                }
                File.Move(temp, file);
            }
            catch (IOException) when (File.Exists(file)) { File.Delete(temp); }
        }
        var key = File.ReadAllBytes(file);
        return key.Length == 32 ? key : throw new InvalidDataException("Invalid local wrapping key.");
    });

    public string Master => "local-v1";
    public void Initialize() => _ = _key.Value;
    public Task<byte[]> WrapAsync(byte[] material, CancellationToken ct)
    {
        using var aes = new AesGcm(_key.Value, 16);
        var output = new byte[28 + material.Length];
        RandomNumberGenerator.Fill(output.AsSpan(0, 12));
        aes.Encrypt(output.AsSpan(0, 12), material, output.AsSpan(28), output.AsSpan(12, 16));
        return Task.FromResult(output);
    }

    public Task<byte[]> UnwrapAsync(string master, byte[] ciphertext, CancellationToken ct)
    {
        if (master != Master || ciphertext.Length != 92)
        {
            throw new CryptographicException();
        }
        using var aes = new AesGcm(_key.Value, 16);
        var key = new byte[64];
        aes.Decrypt(ciphertext.AsSpan(0, 12), ciphertext.AsSpan(28), ciphertext.AsSpan(12, 16), key);
        return Task.FromResult(key);
    }
}
