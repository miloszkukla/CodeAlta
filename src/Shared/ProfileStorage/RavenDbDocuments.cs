using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using CodeAlta.Core.Storage;

namespace CodeAlta.Storage;

// One document per logical item. ID lookups and prefix scans read the database directly, without an
// eventually consistent index. Metadata-only scans let journal readers locate a session without opening it.
internal sealed class RavenDbDocuments : IProfileDocuments, IDisposable
{
    // Carry the attachment flag in the opaque token so a conditional text replacement can
    // remove obsolete binary content in the same transaction, without another read.
    private const string Attached = "attachment/";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly string _root;
    private readonly string _scope;
    private readonly Func<string, bool> _includes;
    private readonly HttpClient _client;
    private readonly X509Certificate2? _certificate;

    internal RavenDbDocuments(Uri endpoint, string name, string root, string? certificate, string? password, Func<string, bool> includes)
    {
        _root = root;
        _scope = "codealta/" + name + "/";
        _includes = includes;
        var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
        if (certificate is not null)
        {
            _certificate = X509CertificateLoader.LoadPkcs12FromFile(certificate, password, X509KeyStorageFlags.EphemeralKeySet);
            handler.ClientCertificates.Add(_certificate);
        }
        _client = new HttpClient(handler) { BaseAddress = endpoint, Timeout = TimeSpan.FromMinutes(2) };
    }

    public void Dispose()
    {
        _client.Dispose();
        _certificate?.Dispose();
    }

    internal void CheckDatabase()
    {
        // Fail before starting a host, including when a missing database would return a 404 for every load.
        using var request = new HttpRequestMessage(HttpMethod.Get, "docs?startsWith=" + Escape(_scope) + "&pageSize=1&metadataOnly=true");
        using var response = Send(request);
    }

    public ProfileDocument? Get(string path) => Load(path, metadataOnly: false) is { } doc ? Materialize(doc) : null;

    public ProfileFileInfo? Stat(string path) => Load(path, metadataOnly: true) is { } doc ? Describe(doc) : null;

    public IReadOnlyList<ProfileDocument> List(string prefix) => Scan(prefix, metadataOnly: false, Materialize);

    public IReadOnlyList<ProfileFileInfo> ListMetadata(string prefix) => Scan(prefix, metadataOnly: true, Describe);

    private JsonElement? Load(string path, bool metadataOnly)
    {
        var relative = Relative(path);
        if (relative.Length == 0) return null;
        var id = Id(relative);
        using var request = new HttpRequestMessage(HttpMethod.Get, "docs?id=" + Escape(id) + (metadataOnly ? "&metadataOnly=true" : ""));
        using var response = Send(request, missingAllowed: true);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        using var json = JsonDocument.Parse(response.Content.ReadAsStream());
        var document = json.RootElement.GetProperty("Results")[0];
        if (document.ValueKind == JsonValueKind.Null) return null;
        if (!string.Equals(document.GetProperty("@metadata").GetProperty("@id").GetString(), id, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Unexpected RavenDB document ID.");
        return document.Clone();
    }

    private List<T> Scan<T>(string prefix, bool metadataOnly, Func<JsonElement, T> read)
    {
        const int pageSize = 128;
        var folder = Relative(prefix);
        var key = folder.Length == 0 ? _scope : Id(folder) + "/";
        var result = new List<T>();
        for (var start = 0; ; )
        {
            var url = $"docs?startsWith={Escape(key)}&start={start}&pageSize={pageSize}" + (metadataOnly ? "&metadataOnly=true" : "");
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = Send(request);
            using var json = JsonDocument.Parse(response.Content.ReadAsStream());
            var items = json.RootElement.GetProperty("Results");
            foreach (var item in items.EnumerateArray())
            {
                if (!item.GetProperty("@metadata").GetProperty("@id").GetString()!.StartsWith(key, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("A profile query returned an unrelated document.");
                result.Add(read(item));
            }
            if (items.GetArrayLength() < pageSize) return result;
            start += items.GetArrayLength();
        }
    }

    private ProfileFileInfo Describe(JsonElement document)
    {
        var metadata = document.GetProperty("@metadata");
        var name = metadata.GetProperty("CodeAlta-Path").GetString()!;
        if (name.Length == 0 || name.Contains('\\') || name.Split('/').Any(part => part is "" or "." or "..")
            || Path.IsPathRooted(name) || !_includes(name)
            || !string.Equals(metadata.GetProperty("@id").GetString(), Id(name), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Invalid RavenDB profile name.");
        var path = Path.GetFullPath(name, _root);
        if (Relative(path) != name) throw new InvalidDataException("Non-canonical RavenDB profile name.");
        return new(path, metadata.GetProperty("CodeAlta-Length").GetInt64(),
            new DateTime(metadata.GetProperty("CodeAlta-Modified").GetInt64(), DateTimeKind.Utc),
            (metadata.TryGetProperty("@attachments", out _) ? Attached : "") + metadata.GetProperty("@change-vector").GetString()!);
    }

    private ProfileDocument Materialize(JsonElement document)
    {
        var info = Describe(document);
        byte[] content;
        if (document.TryGetProperty("Data", out var data))
        {
            // Structured records (including SQL rows) are editable and queryable in Studio.
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer)) data.WriteTo(writer);
            content = buffer.ToArray();
        }
        else if (document.TryGetProperty("Text", out var text)) content = Utf8.GetBytes(text.GetString()!);
        else
        {
            var digest = document.GetProperty("Sha256").GetString();
            var id = document.GetProperty("@metadata").GetProperty("@id").GetString()!;
            using var request = new HttpRequestMessage(HttpMethod.Get, "attachments?id=" + Escape(id) + "&name=content");
            using var response = Send(request);
            content = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            if (content.LongLength != info.Length || Convert.ToHexString(SHA256.HashData(content)) != digest)
                throw new ProfileConflictException();
        }
        return new(info.Path, content, info.Version, info.LastWriteTimeUtc);
    }

    public IReadOnlyList<string?> Commit(IReadOnlyList<ProfileChange> changes)
    {
        if (changes.Count == 0) return [];
        using var body = new MemoryStream();
        var parts = new List<byte[]>();
        var indices = new int[changes.Count];
        var attachments = new bool[changes.Count];
        var index = 0;
        using (var writer = new Utf8JsonWriter(body))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("Commands");
            for (var i = 0; i < changes.Count; i++)
            {
                var change = changes[i];
                var path = Relative(change.Path);
                if (path.Length == 0) throw new InvalidDataException("A document must have a name.");
                var id = Id(path);
                indices[i] = index++;
                writer.WriteStartObject();
                writer.WriteString("Type", change.Content is null ? "DELETE" : "PUT");
                writer.WriteString("Id", id);
                var expected = change.ExpectedVersion;
                var attached = expected?.StartsWith(Attached, StringComparison.Ordinal) == true;
                if (expected is not null) writer.WriteString("ChangeVector", attached ? expected[Attached.Length..] : expected);
                var binary = change.Content is not null && WriteDocument(writer, path, change);
                writer.WriteEndObject();

                if (change.Content is null) continue;
                if (!binary && expected is null)
                    attached = Stat(change.Path)?.Version.StartsWith(Attached, StringComparison.Ordinal) == true;
                if (binary || attached)
                {
                    indices[i] = index++;
                    attachments[i] = binary;
                    writer.WriteStartObject();
                    writer.WriteString("Type", binary ? "AttachmentPUT" : "AttachmentDELETE");
                    writer.WriteString("Id", id);
                    writer.WriteString("Name", "content");
                    if (binary)
                    {
                        parts.Add(change.Content);
                        writer.WriteString("ContentType", "application/octet-stream");
                    }
                    writer.WriteEndObject();
                }
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        EncodeSurrogatePairs(body);
        body.Position = 0;
        using var request = new HttpRequestMessage(HttpMethod.Post, "bulk_docs");
        var json = new StreamContent(body);
        json.Headers.ContentType = new("application/json");
        if (parts.Count == 0) request.Content = json;
        else
        {
            var multipart = new MultipartContent("mixed") { json };
            request.Content = multipart;
            foreach (var bytes in parts)
            {
                var item = new ByteArrayContent(bytes);
                item.Headers.Add("Command-Type", "AttachmentStream");
                multipart.Add(item);
            }
        }

        using var response = Send(request);
        using var result = JsonDocument.Parse(response.Content.ReadAsStream());
        var results = result.RootElement.GetProperty("Results");
        var versions = new string?[changes.Count];
        for (var i = 0; i < changes.Count; i++)
        {
            if (changes[i].Content is null) continue;
            var command = results[indices[i]];
            versions[i] = command.TryGetProperty("DocumentChangeVector", out var vector)
                ? vector.GetString() : command.GetProperty("@change-vector").GetString();
            if (string.IsNullOrEmpty(versions[i])) throw new InvalidDataException("No version returned for a RavenDB write.");
            if (attachments[i]) versions[i] = Attached + versions[i];
        }
        return versions;
    }

    // RavenDB can decode a JSON-escaped surrogate pair as two replacement characters. Emit those
    // scalars directly as UTF-8. Skip each other escape as a unit so literal "\\u..." stays literal.
    private static void EncodeSurrogatePairs(MemoryStream body)
    {
        var json = body.GetBuffer().AsSpan(0, checked((int)body.Length));
        var written = 0;
        for (var read = 0; read < json.Length;)
        {
            var next = json[read..].IndexOf((byte)'\\');
            var count = next < 0 ? json.Length - read : next;
            if (read != written) json.Slice(read, count).CopyTo(json[written..]);
            read += count;
            written += count;
            if (next < 0) break;

            var token = json[read..];
            if (token.Length >= 12 && token[1] == 'u' && token[6..].StartsWith("\\u"u8)
                && Rune.TryCreate(Hex(token[2..6]), Hex(token[8..12]), out var scalar))
            {
                written += scalar.EncodeToUtf8(json[written..]);
                read += 12;
                continue;
            }

            token[..2].CopyTo(json[written..]);
            read += 2;
            written += 2;
        }
        body.SetLength(written);

        static char Hex(ReadOnlySpan<byte> value)
            => (char)ushort.Parse(value, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static bool WriteDocument(Utf8JsonWriter writer, string path, ProfileChange change)
    {
        var bytes = change.Content!;
        var binary = false;
        writer.WriteStartObject("Document");
        if (change.Json || IsCompactJson(path, bytes))
        {
            writer.WritePropertyName("Data");
            writer.WriteRawValue(bytes);
        }
        else if (TryText(path, bytes, out var text)) writer.WriteString("Text", text);
        else
        {
            binary = true;
            writer.WriteString("Sha256", Convert.ToHexString(SHA256.HashData(bytes)));
        }
        writer.WriteStartObject("@metadata");
        writer.WriteString("@collection", Collection(path));
        writer.WriteString("CodeAlta-Path", path);
        writer.WriteNumber("CodeAlta-Length", bytes.LongLength);
        writer.WriteNumber("CodeAlta-Modified", (change.ModifiedUtc ?? DateTime.UtcNow).Ticks);
        writer.WriteEndObject();
        writer.WriteEndObject();
        return binary;
    }

    // Only lift existing JSON into a queryable field when serialization preserves the bytes.
    // In particular, keep indented settings and offset-addressed JSONL journals verbatim.
    private static bool IsCompactJson(string path, byte[] bytes)
    {
        if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || path.Contains(".attachments/", StringComparison.Ordinal))
            return false;
        try
        {
            using var json = JsonDocument.Parse(bytes);
            if (json.RootElement.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)) return false;
            using var output = new MemoryStream();
            using (var writer = new Utf8JsonWriter(output)) json.RootElement.WriteTo(writer);
            return bytes.AsSpan().SequenceEqual(output.GetBuffer().AsSpan(0, (int)output.Length));
        }
        catch (JsonException) { return false; }
    }

    private static bool TryText(string path, byte[] bytes, out string? text)
    {
        text = null;
        if (path.Contains(".attachments/", StringComparison.Ordinal) || path.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)
            || bytes.AsSpan().Contains((byte)0)) return false;
        try { text = Utf8.GetString(bytes); return true; }
        catch (DecoderFallbackException) { return false; }
    }

    private static string Collection(string path)
    {
        if (path.Contains(".sqlite3/", StringComparison.Ordinal)) return "CodeAltaDatabaseRecords";
        if (path.Contains(".attachments/", StringComparison.Ordinal)) return "CodeAltaAttachments";
        if (path.EndsWith(".jsonl", StringComparison.Ordinal)) return "CodeAltaJournals";
        return path.Split('/')[0] switch
        {
            "projects" => "CodeAltaProjects",
            "spaces" => "CodeAltaSpaces",
            "labels" => "CodeAltaLabels",
            "artifacts" => "CodeAltaArtifacts",
            "plugin-data" => "CodeAltaPluginState",
            "memory" => "CodeAltaMemory",
            "tasks" => "CodeAltaTasks",
            "plans" => "CodeAltaPlans",
            _ => "CodeAltaProfileItems",
        };
    }

    private string Relative(string path)
    {
        var relative = Path.GetRelativePath(_root, Path.GetFullPath(path)).Replace(Path.DirectorySeparatorChar, '/').TrimEnd('/');
        if (relative == ".") return "";
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith("../", StringComparison.Ordinal)
            || relative.Contains('\\') || !_includes(relative))
            throw new InvalidDataException("The item is outside the registered profile.");
        return relative;
    }

    // RavenDB keys are case insensitive. Escape uppercase and non-ASCII bytes on case-sensitive hosts
    // so two distinct paths cannot address the same document. Slashes preserve the directory hierarchy.
    private string Id(string path)
    {
        var id = new StringBuilder(_scope);
        foreach (var b in Utf8.GetBytes(OperatingSystem.IsWindows() ? path.ToLowerInvariant() : path))
        {
            var c = (char)b;
            if (char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '/' or '-' or '_' or '.') id.Append(c);
            else id.Append('~').Append(b.ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
        }
        return id.ToString();
    }

    private static string Escape(string value) => Uri.EscapeDataString(value);

    // Keep unauthorized response bodies, certificate details and profile content out of logs.
    private HttpResponseMessage Send(HttpRequestMessage request, bool missingAllowed = false)
    {
        HttpResponseMessage response;
        try { response = _client.Send(request); }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException)
        {
            throw new IOException("RavenDB could not be reached. Check the URL, certificate and network.");
        }
        if (response.IsSuccessStatusCode || missingAllowed && response.StatusCode == HttpStatusCode.NotFound) return response;
        var status = response.StatusCode;
        response.Dispose();
        if (status == HttpStatusCode.Conflict) throw new ProfileConflictException();
        throw new IOException($"RavenDB returned HTTP {(int)status}. Check the database and client permissions.");
    }
}
