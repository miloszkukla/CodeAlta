using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using CodeAlta.Core.Storage;

namespace CodeAlta.Storage;

// One document per logical item. ID lookups and prefix scans read the database directly, without an
// eventually consistent index. Metadata-only scans let journal readers locate a session without opening it.
internal sealed class RavenDbDocuments : IProfileDocuments, INativeProfileStorage, IDisposable
{
    // Carry the attachment flag in the opaque token so a conditional text replacement can
    // remove obsolete binary content in the same transaction, without another read.
    private const string Attached = "attachment/";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly string _root;
    private readonly string _scope;
    private readonly Func<string, bool> _includes;
    private readonly HttpClient _client;
    private readonly RavenDbProtection? _protection;
    private readonly bool _server;
    private readonly string? _nativeRoot;
    private readonly X509Certificate2? _certificate;

    internal RavenDbDocuments(Uri endpoint, string name, string root, string? certificate, string? password, Func<string, bool> includes,
        RavenDbProtection? protection, bool server, string? nativeRoot, IEnumerable<string> privateFiles)
    {
        _root = root;
        _scope = "codealta/" + name + "/";
        _includes = includes;
        _server = server;
        _protection = protection;
        _nativeRoot = nativeRoot is null ? null : Path.Combine(Path.GetFullPath(nativeRoot),
            Convert.ToHexStringLower(SHA256.HashData(Utf8.GetBytes(_scope))));
        var files = privateFiles.Select(Path.GetFullPath);
        PrivatePaths = _nativeRoot is null ? files.ToArray() : files.Append(_nativeRoot).ToArray();
        var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
        if (certificate is not null)
        {
            _certificate = X509CertificateLoader.LoadPkcs12FromFile(certificate, password, X509KeyStorageFlags.EphemeralKeySet);
            handler.ClientCertificates.Add(_certificate);
        }
        _client = new HttpClient(handler) { BaseAddress = endpoint, Timeout = TimeSpan.FromMinutes(2) };
    }

    public IReadOnlyList<string> PrivatePaths { get; }

    public string WorktreesRoot(string globalRoot) => Path.Combine(_nativeRoot ?? globalRoot, "worktrees");

    public string BrowserProfilesRoot(string stateRoot)
    {
        if (_nativeRoot is null) return Path.Combine(stateRoot, "browser", "profiles");
        var relative = Path.GetRelativePath(_root, stateRoot);
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || Path.IsPathRooted(relative)) throw new IOException("Invalid browser profile root.");
        return Path.GetFullPath(Path.Combine(_nativeRoot, relative, "browser", "profiles"));
    }

    public string? PackageRoot => _scope.StartsWith("codealta/profile/", StringComparison.Ordinal)
        ? Path.Combine(_root, "tool-packages") : null;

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

        // A deployment that lost the key must fail before it creates a new local identity.
        var marker = Path.Combine(_root, RavenDbProtection.Marker);
        var existing = Stat(marker);
        if (_protection is null)
        {
            if (existing is not null) throw new IOException("This profile requires CODEALTA_RAVENDB_KEY_FILE.");
            return;
        }
        if (existing is null)
        {
            try { Commit([new(marker, "CodeAlta"u8.ToArray(), "")]); }
            catch (ProfileConflictException) { /* Another opener created the marker. */ }
        }
        if (Get(marker) is not { } keyCheck || !keyCheck.Content.AsSpan().SequenceEqual("CodeAlta"u8))
            throw new IOException("Invalid protected profile marker.");
    }

    public ProfileDocument? Get(string path) => Load(path, metadataOnly: false) is { } doc ? Materialize(doc) : null;

    public IReadOnlyList<ProfileDocument?> GetMany(IReadOnlyList<string> paths)
        => LoadMany(paths, metadataOnly: false, Materialize);

    private IReadOnlyList<T?> LoadMany<T>(IReadOnlyList<string> paths, bool metadataOnly, Func<JsonElement, T> convert) where T : class
    {
        if (paths.Count == 0) return [];
        // For one missing ID RavenDB sends HTTP 404. A multi-get with several IDs returns null entries.
        if (paths.Count == 1) return [Load(paths[0], metadataOnly) is { } single ? convert(single) : null];
        var ids = paths.Select(path => Id(Relative(path))).ToArray();
        using var request = JsonPost(metadataOnly ? "docs?metadataOnly=true" : "docs", writer =>
        {
            writer.WriteStartArray("Ids");
            foreach (var id in ids) writer.WriteStringValue(id);
            writer.WriteEndArray();
        });
        using var response = Send(request);
        using var body = JsonDocument.Parse(response.Content.ReadAsStream());
        var results = body.RootElement.GetProperty("Results");
        if (results.GetArrayLength() != paths.Count) throw new InvalidDataException("Incomplete RavenDB multi-get.");
        var items = new T?[paths.Count];
        for (var index = 0; index < items.Length; index++)
        {
            var document = results[index];
            if (document.ValueKind == JsonValueKind.Null) continue;
            if (!string.Equals(document.GetProperty("@metadata").GetProperty("@id").GetString(), ids[index], StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Unexpected RavenDB document ID.");
            items[index] = convert(document);
        }
        return items;
    }

    // Only validated field names and fixed operators enter the text. Values including the profile scope
    // are parameters. Wait on the dynamic index so an immediately preceding save is visible to the caller.
    public IReadOnlyList<ProfileDocument> Query(string prefix, params ProfileFilter[] filters)
    {
        if (filters.Length == 0) return List(prefix);
        var folder = Relative(prefix);
        var key = folder.Length == 0 ? _scope : Id(folder) + "/";
        // The entity collections are homogeneous. Generic directory trees can span several collections.
        var collection = Collection(folder + "/") switch
        {
            "CodeAltaCoordinator" => "CodeAltaCoordinator",
            "CodeAltaRecords" => "CodeAltaRecords",
            "CodeAltaPluginRecords" => "CodeAltaPluginRecords",
            "CodeAltaSearch" => "CodeAltaSearch",
            _ => "@all_docs",
        };
        var query = new StringBuilder("from ").Append(collection).Append(" as d where startsWith(id(d), $prefix)");
        for (var i = 0; i < filters.Length; i++)
        {
            var filter = filters[i];
            filter.Validate();
            var field = "d.Data." + filter.Field;
            var value = "$p" + i;
            query.Append(" and ").Append(filter.Comparison switch
            {
                ProfileComparison.Equal when filter.Value is string => $"exact({field} = {value})",
                ProfileComparison.Equal => $"{field} = {value}",
                ProfileComparison.StartsWith => $"exact(startsWith({field}, {value}))",
                ProfileComparison.Greater => $"{field} > {value}",
                ProfileComparison.Less => $"{field} < {value}",
                ProfileComparison.AtLeast => $"{field} >= {value}",
                ProfileComparison.AtMost => $"{field} <= {value}",
                ProfileComparison.Search => $"search({field}, {value}, and)",
                ProfileComparison.SearchAny => $"search({field}, {value}, or)",
                _ => throw new ArgumentOutOfRangeException(nameof(filters)),
            });
        }
        query.Append(" order by id(d) limit $start, $size");
        const int pageSize = 128;
        var items = new List<ProfileDocument>();
        while (true)
        {
            using var request = JsonPost("queries", writer =>
            {
                writer.WriteString("Query", query.ToString());
                writer.WriteBoolean("WaitForNonStaleResults", true);
                writer.WriteString("WaitForNonStaleResultsTimeout", "00:00:30");
                writer.WriteStartObject("QueryParameters");
                writer.WriteString("prefix", key);
                writer.WriteNumber("start", items.Count);
                writer.WriteNumber("size", pageSize);
                for (var i = 0; i < filters.Length; i++)
                {
                    writer.WritePropertyName("p" + i);
                    switch (filters[i].Value)
                    {
                        case string text: writer.WriteStringValue(text); break;
                        case int number: writer.WriteNumberValue(number); break;
                        case long number: writer.WriteNumberValue(number); break;
                        case decimal number: writer.WriteNumberValue(number); break;
                        case double number: writer.WriteNumberValue(number); break;
                        case bool flag: writer.WriteBooleanValue(flag); break;
                        case null: writer.WriteNullValue(); break;
                        default: throw new ArgumentException("Unsupported query parameter.", nameof(filters));
                    }
                }
                writer.WriteEndObject();
            });
            using var response = Send(request);
            using var body = JsonDocument.Parse(response.Content.ReadAsStream());
            var result = body.RootElement;
            if (result.GetProperty("IsStale").GetBoolean()) throw new IOException("RavenDB returned a stale index.");
            var page = result.GetProperty("Results");
            foreach (var document in page.EnumerateArray())
            {
                if (!document.GetProperty("@metadata").GetProperty("@id").GetString()!.StartsWith(key, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Unexpected RavenDB query result outside the requested prefix.");
                items.Add(Materialize(document));
            }
            if (page.GetArrayLength() < pageSize || result.GetProperty("TotalResults").GetInt64() <= items.Count) return items;
        }
    }

    private static HttpRequestMessage JsonPost(string endpoint, Action<Utf8JsonWriter> write)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }
        EncodeSurrogatePairs(buffer);
        var content = new ByteArrayContent(buffer.GetBuffer(), 0, (int)buffer.Length);
        content.Headers.ContentType = new("application/json");
        return new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = content };
    }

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
        var path = Relative(info.Path);
        if (RavenDbProtection.Required(path, _server))
        {
            if (_protection is null) throw new IOException("This item requires CODEALTA_RAVENDB_KEY_FILE.");
            content = _protection.Read(document, Id(path), info.Length);
        }
        else if (document.TryGetProperty("Data", out var data))
        {
            // Structured records are queryable in Studio.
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
        // Unconditional replacement of an attachment by text must remove its old bytes in the
        // same batch. Read just the metadata of the affected IDs in a single request.
        var uncheckedPaths = changes.Where(change => change.ExpectedVersion is null && change.Content is not null)
            .Select(change => change.Path).ToArray();
        var previous = LoadMany(uncheckedPaths, metadataOnly: true, Describe);
        var previousIndex = 0;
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
                if (expected is null)
                    attached = previous[previousIndex++]?.Version.StartsWith(Attached, StringComparison.Ordinal) == true;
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

    private bool WriteDocument(Utf8JsonWriter writer, string path, ProfileChange change)
    {
        var bytes = change.Content!;
        var binary = false;
        writer.WriteStartObject("Document");
        var protect = RavenDbProtection.Required(path, _server);
        if (protect)
        {
            if (_protection is null) throw new IOException("This item requires CODEALTA_RAVENDB_KEY_FILE.");
            _protection.Write(writer, Id(path), bytes);
        }
        else if (change.Json || IsCompactJson(path, bytes))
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
        writer.WriteString("@collection", protect ? "CodeAltaProtected" : Collection(path));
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
        if (path.StartsWith("tool-packages/", StringComparison.Ordinal)) return "CodeAltaPackages";
        if (path.Contains("/.locks/", StringComparison.Ordinal) || path.StartsWith(".locks/", StringComparison.Ordinal)) return "CodeAltaLocks";
        if (path.StartsWith("logs/", StringComparison.Ordinal) || path.StartsWith("dev/logs/", StringComparison.Ordinal)
            || path.StartsWith("cli/logs/", StringComparison.Ordinal) || path.StartsWith("dev/cli/logs/", StringComparison.Ordinal)
            || path.StartsWith("desktop/logs/", StringComparison.Ordinal) || path.StartsWith("dev/desktop/logs/", StringComparison.Ordinal))
            return "CodeAltaLogs";
        if (path.StartsWith("coordinator/", StringComparison.Ordinal)) return "CodeAltaCoordinator";
        if (path.Contains("/search.sqlite3/", StringComparison.Ordinal)) return "CodeAltaSearch";
        if (path.Contains("/alta.sqlite3/plugins/", StringComparison.Ordinal) && path.Contains("/records/", StringComparison.Ordinal))
            return "CodeAltaPluginRecords";
        if (path.Contains("/alta.sqlite3/", StringComparison.Ordinal)) return "CodeAltaRecords";
        if (path.StartsWith("saved_statistics_after_deleted_sessions/", StringComparison.Ordinal)) return "CodeAltaStatisticsArchives";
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
