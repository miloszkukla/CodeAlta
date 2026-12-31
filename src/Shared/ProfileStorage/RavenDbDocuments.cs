using System.Buffers;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodeAlta.Storage;

internal sealed record StoredFile(string Path, long Length, long ModifiedUtcTicks, bool Executable, string[] Blocks);
internal sealed record Manifest(int Format, Guid Revision, List<StoredFile> Files)
{
    [JsonPropertyName("@metadata")]
    public Dictionary<string, string> Metadata => new() { ["@collection"] = "CodeAltaProfiles" };
}
internal sealed record WorkingCopy(string Identity, Guid Revision, Guid? Pending = null);

[JsonSerializable(typeof(Manifest))]
[JsonSerializable(typeof(WorkingCopy))]
internal sealed partial class StorageJson : JsonSerializerContext;

// Use the document REST API so the host keeps its Native AOT contract. A profile is a single transaction:
// the manifest's change vector guards every block put and delete in the same /bulk_docs batch.
internal sealed class RavenDbDocuments : IDisposable
{
    internal const int BlockSize = 1024 * 1024;
    private readonly HttpClient _client;
    private readonly X509Certificate2? _certificate;
    private readonly string _id;
    private string _changeVector = string.Empty; // Empty requires a new document. Null would overwrite any revision.

    internal string Identity { get; }

    internal RavenDbDocuments(Uri endpoint, string profile, string? certificate, string? password)
    {
        _id = "codealta/" + profile;
        Identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint.AbsoluteUri + _id)));
        var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
        if (certificate is not null)
        {
            _certificate = X509CertificateLoader.LoadPkcs12FromFile(certificate, password, X509KeyStorageFlags.EphemeralKeySet);
            handler.ClientCertificates.Add(_certificate);
        }
        _client = new HttpClient(handler) { BaseAddress = endpoint, Timeout = TimeSpan.FromMinutes(5) };
    }

    public void Dispose()
    {
        _client.Dispose();
        _certificate?.Dispose();
    }

    internal Manifest? Load()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "docs?id=" + _id);
        using var response = _client.Send(request);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            _changeVector = string.Empty;
            return null;
        }
        using var json = Results(response);
        var document = json.RootElement.GetProperty("Results")[0];
        _changeVector = ChangeVector(document.GetProperty("@metadata"));
        var manifest = document.Deserialize(StorageJson.Default.Manifest);
        if (manifest is not { Format: 1, Files: not null } || manifest.Revision == Guid.Empty)
            throw new InvalidDataException();
        // A revision made during an attachment batch may contain the new manifest and the old attachments.
        // Refuse to open an incomplete revision even if the working directory still has a previous copy.
        var metadata = document.GetProperty("@metadata");
        var expected = manifest.Files.SelectMany(file => file.Blocks).ToHashSet(StringComparer.Ordinal);
        if (metadata.TryGetProperty("@attachments", out var attachments))
        {
            foreach (var attachment in attachments.EnumerateArray())
                if (attachment.GetProperty("Name").GetString() is not { } name || !expected.Remove(name))
                    throw new InvalidDataException();
        }
        if (expected.Count != 0) throw new ProfileStorageFailure("RavenDB profile attachments are missing. Restore a complete profile revision.");
        return manifest;
    }

    internal void ReadBlocks(StoredFile file, Stream output)
    {
        foreach (var hash in file.Blocks)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "attachments?id=" + _id + "&name=" + hash);
            using var response = _client.Send(request);
            response.EnsureSuccessStatusCode();
            using var input = response.Content.ReadAsStream();
            var length = (int)Math.Min(BlockSize, file.Length - output.Position);
            var buffer = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                var bytes = buffer.AsSpan(0, length);
                input.ReadExactly(bytes);
                if (input.ReadByte() != -1 || Convert.ToHexString(SHA256.HashData(bytes)) != hash)
                    throw new InvalidDataException();
                output.Write(bytes);
            }
            finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        }
        if (output.Length != file.Length) throw new InvalidDataException();
    }

    // One multipart request, with binary streams in the order of the AttachmentPUT commands.
    // RavenDB can retain the complete previous set of attachments with each document revision.
    internal void Commit(FileStream data, List<(string Hash, int Length)> added, Manifest manifest, IEnumerable<string> removed)
    {
        using var commands = new MemoryStream();
        using (var writer = new Utf8JsonWriter(commands))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("Commands");
            writer.WriteStartObject();
            writer.WriteString("Type", "PUT");
            writer.WriteString("Id", _id);
            writer.WriteString("ChangeVector", _changeVector);
            writer.WritePropertyName("Document");
            JsonSerializer.Serialize(writer, manifest, StorageJson.Default.Manifest);
            writer.WriteEndObject();

            foreach (var (hash, _) in added) AttachmentCommand("AttachmentPUT", hash);
            foreach (var hash in removed) AttachmentCommand("AttachmentDELETE", hash);
            writer.WriteEndArray();
            writer.WriteEndObject();

            void AttachmentCommand(string type, string hash)
            {
                writer.WriteStartObject();
                writer.WriteString("Type", type);
                writer.WriteString("Id", _id);
                writer.WriteString("Name", hash);
                writer.WriteString("ContentType", "application/octet-stream");
                writer.WriteEndObject();
            }
        }

        data.Position = 0;
        commands.Position = 0;
        using var request = new HttpRequestMessage(HttpMethod.Post, "bulk_docs");
        var json = new StreamContent(commands);
        json.Headers.ContentType = new("application/json");
        if (added.Count == 0) request.Content = json;
        else
        {
            var multipart = new MultipartContent("mixed") { json };
            request.Content = multipart;
            foreach (var (_, length) in added)
            {
                var block = new BlockContent(data, length);
                block.Headers.Add("Command-Type", "AttachmentStream");
                multipart.Add(block);
            }
        }

        using var response = _client.Send(request);
        using var result = Results(response);
        var results = result.RootElement.GetProperty("Results");
        // An attachment mutation advances the parent document beyond the vector of the PUT.
        _changeVector = results.GetArrayLength() == 1 ? ChangeVector(results[0])
            : results[1].GetProperty("DocumentChangeVector").GetString() ?? throw new InvalidDataException();
    }

    // MultipartContent serializes its parts in order. All parts borrow the same private spool.
    private sealed class BlockContent(Stream data, int length) : HttpContent
    {
        protected override bool TryComputeLength(out long size) { size = length; return true; }

        protected override void SerializeToStream(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                data.ReadExactly(buffer, 0, length);
                stream.Write(buffer, 0, length);
            }
            finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            SerializeToStream(stream, context, CancellationToken.None);
            return Task.CompletedTask;
        }
    }

    private static string ChangeVector(JsonElement result)
        => result.GetProperty("@change-vector").GetString() is { Length: > 0 } vector ? vector : throw new InvalidDataException();

    private static JsonDocument Results(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.Conflict) throw ProfileStorageFailure.Conflict();
        if (!response.IsSuccessStatusCode)
            throw new ProfileStorageFailure($"RavenDB returned HTTP {(int)response.StatusCode}. Check the database and client permissions.");
        return JsonDocument.Parse(response.Content.ReadAsStream());
    }
}

internal sealed class ProfileStorageFailure(string message) : IOException(message)
{
    internal static ProfileStorageFailure Conflict()
        => new("The RavenDB profile has changed or belongs to a different working directory. Keep the local files and restore into a new, empty directory.");
}
