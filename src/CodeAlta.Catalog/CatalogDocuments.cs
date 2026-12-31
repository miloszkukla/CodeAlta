using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog.Bookmarks;
using CodeAlta.Core.Storage;

namespace CodeAlta.Catalog;

// A collection under one instance's logical database name. Keys can be file paths and provider
// identifiers, so they are encoded independently of OS path rules and case folding.
internal sealed class CatalogDocuments<T> where T : class
{
    private readonly JsonTypeInfo<T> _type;

    internal CatalogDocuments(IApplicationDatabase database, string collection, JsonTypeInfo<T> type, string? partition = null)
    {
        Store = database.Documents ?? throw new InvalidOperationException("The database has no document provider.");
        _type = type;
        var root = Path.Combine(database.DatabasePath, collection);
        Prefix = (partition is null ? root : Path.Combine(root, Key(partition))) + Path.DirectorySeparatorChar;
    }

    internal IProfileDocuments Store { get; }
    internal string Prefix { get; }
    internal string PathOf(string id) => Prefix + Key(id);
    private static string Key(string id) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id)));

    internal CatalogItem<T>? Get(string id) => Store.Get(PathOf(id)) is { } document ? Decode(document) : null;

    internal IEnumerable<CatalogItem<T>> GetMany(IEnumerable<string> ids)
    {
        foreach (var document in Store.GetMany([.. ids.Select(PathOf)]))
            if (document is not null && Decode(document) is { } item) yield return item;
    }

    internal IEnumerable<CatalogItem<T>> Read(params ProfileFilter[] filters)
    {
        var documents = filters.Length == 0 ? Store.List(Prefix) : Store.Query(Prefix, filters);
        foreach (var document in documents)
            if (Decode(document) is { } item) yield return item;
    }

    internal ProfileChange Put(string id, T value, string? version)
        => new(PathOf(id), JsonSerializer.SerializeToUtf8Bytes(value, _type), version, Json: true);

    internal ProfileChange? Delete(string id)
        => Store.Stat(PathOf(id)) is { } item ? new(item.Path, null, item.Version) : null;

    private CatalogItem<T>? Decode(ProfileDocument document)
    {
        try
        {
            return JsonSerializer.Deserialize(document.Content, _type) is { } value
                ? new(document.Path, document.Version, value) : null;
        }
        catch (JsonException)
        {
            // Like an unreadable catalog row, this record cannot be used. Other entries still load.
            return null;
        }
    }
}

internal sealed record CatalogItem<T>(string Path, string Version, T Value);

// Journal names in shared projections and indexes are relative to the sessions directory.
// A client on another machine may use a different absolute profile path and path separator.
internal sealed class JournalDocumentPaths
{
    private readonly string? _sessions;

    internal JournalDocumentPaths(IApplicationDatabase database)
    {
        if (Path.GetDirectoryName(Path.GetDirectoryName(database.DatabasePath)) is not { } stateRoot) return;
        var sessions = new AgentRuntimePathLayout(stateRoot).SessionsRootPath;
        if (ProfileDocuments.For(sessions) == database.Documents) _sessions = sessions;
    }

    internal string Store(string path)
    {
        if (_sessions is null || !Path.IsPathFullyQualified(path)) return path;
        var relative = Path.GetRelativePath(_sessions, path).Replace(Path.DirectorySeparatorChar, '/');
        return Valid(relative) ? relative : path;
    }

    internal string Resolve(string path)
        => _sessions is not null && Valid(path) ? Path.Combine(_sessions, path.Replace('/', Path.DirectorySeparatorChar)) : path;

    private static bool Valid(string relative)
        => !relative.Contains('\\') && !relative.Contains(':') && !relative.Contains('\0')
            && relative.Split('/').All(part => part is not ("" or "." or ".."));
}

internal static class CatalogDocuments
{
    // Match the database-unavailable contract of the derived index, headers and scheduled resumes.
    internal static async Task<T?> TryAsync<T>(Func<T> action, CancellationToken cancellationToken)
    {
        try { return await Task.Run(action, cancellationToken).ConfigureAwait(false); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            return default;
        }
    }
}

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(Bookmark))]
[JsonSerializable(typeof(SessionResumeRecord))]
[JsonSerializable(typeof(AgentExternalConversationHeaderRecord))]
[JsonSerializable(typeof(AgentSessionJournalIndexRow))]
[JsonSerializable(typeof(AgentSessionJournalIndexTurn))]
[JsonSerializable(typeof(AgentSessionJournalIndexUsage))]
[JsonSerializable(typeof(SessionListDocument))]
[JsonSerializable(typeof(SessionDetailDocument))]
internal sealed partial class CatalogDocumentJsonContext : JsonSerializerContext;
