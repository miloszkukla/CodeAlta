using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodeAlta.Storage;

// Client-side protection for the credentials and data-encryption keys a host owns. The root
// key and RavenDB connection credentials must remain outside the database they unlock.
internal sealed class RavenDbProtection : IDisposable
{
    internal const string Marker = ".profile-protection";
    private const int NonceLength = 12;
    private const int TagLength = 16;
    private readonly byte[] _key;

    internal RavenDbProtection(string path)
    {
        if (!Path.IsPathFullyQualified(path))
            throw new IOException("CODEALTA_RAVENDB_KEY_FILE must be an absolute path.");
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length != 32)
            throw new IOException("CODEALTA_RAVENDB_KEY_FILE must contain 32 random bytes.");
        _key = new byte[32];
        file.ReadExactly(_key);
    }

    public void Dispose() => CryptographicOperations.ZeroMemory(_key);

    internal void Write(Utf8JsonWriter writer, string id, byte[] content)
    {
        var envelope = new byte[NonceLength + TagLength + content.Length];
        var nonce = envelope.AsSpan(0, NonceLength);
        RandomNumberGenerator.Fill(nonce);
        using var cipher = new AesGcm(_key, TagLength);
        cipher.Encrypt(nonce, content, envelope.AsSpan(NonceLength + TagLength), envelope.AsSpan(NonceLength, TagLength), Context(id));
        writer.WriteBase64String("ProtectedV1", envelope);
    }

    internal byte[] Read(JsonElement document, string id, long length)
    {
        if (!document.TryGetProperty("ProtectedV1", out var value) || value.ValueKind != JsonValueKind.String
            || !value.TryGetBytesFromBase64(out var envelope) || envelope.Length < NonceLength + TagLength
            || length != envelope.Length - NonceLength - TagLength)
            throw new InvalidDataException("Invalid protected profile document.");
        var plain = new byte[envelope.Length - NonceLength - TagLength];
        try
        {
            using var cipher = new AesGcm(_key, TagLength);
            cipher.Decrypt(envelope.AsSpan(0, NonceLength), envelope.AsSpan(NonceLength + TagLength),
                envelope.AsSpan(NonceLength, TagLength), plain, Context(id));
            return plain;
        }
        catch (CryptographicException)
        {
            CryptographicOperations.ZeroMemory(plain);
            throw new IOException("Cannot authenticate protected profile data. Check CODEALTA_RAVENDB_KEY_FILE and database integrity.");
        }
    }

    private static byte[] Context(string id) => Encoding.UTF8.GetBytes("CodeAlta/ProtectedV1/" + id);

    internal static bool Required(string path, bool server)
    {
        if (path == Marker) return true;
        ReadOnlySpan<string> parts = path.ToLowerInvariant().Split('/');
        if (server) return parts is ["keys", ..] or ["tls", "own-certificate.sealed"] or ["setup-code.json"];
        if (parts is ["dev", ..]) parts = parts[1..];
        if (parts is ["cli", ..]) parts = parts[1..];
        if (parts is ["plugin-data", var plugin, ..])
        {
            if (plugin.StartsWith("builtin_", StringComparison.Ordinal)) plugin = plugin[8..];
            return plugin switch
            {
                "artifact-drives" => true,
                "mobile" => parts is [_, _, "mobile-access.json" or "mobile-push.json"],
                "pseudonymizer" => parts is [_, _, "sessions", ..],
                _ => false,
            };
        }
        return parts is ["secrets", ..]
            or ["auth", "copilot" or "copilot-policy" or "xai" or "mistral-vibe" or "mcp" or "openai-codex-subscription", ..]
            or ["artifacts", "origin.key"]
            or ["fleet", "device-key.json" or "trusted-devices.json" or "paired-machines.json" or "paired-owner.json"
                or "servers.json" or "servers" or "tunnel-access" or "approvals-used.json" or "environment-admissions.json", ..];
    }
}
