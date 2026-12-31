namespace CodeAlta.Core.Storage;

/// <summary>A document at a logical profile path, with its opaque concurrency token.</summary>
public sealed record ProfileDocument(string Path, byte[] Content, string Version, DateTime ModifiedUtc);

/// <summary>Metadata for a named document. Listing a directory need not download the contents of its items.</summary>
public sealed record ProfileFileInfo(string Path, long Length, DateTime LastWriteTimeUtc, string Version);

/// <summary>
/// A single write. Null content deletes. Null version replaces unconditionally, empty requires absence,
/// and any other value requires that exact version. JSON content is a structured object, not opaque bytes.
/// </summary>
public sealed record ProfileChange(string Path, byte[]? Content, string? ExpectedVersion = null, bool Json = false,
    DateTime? ModifiedUtc = null);

/// <summary>A conditional write failed because another writer changed the document.</summary>
public sealed class ProfileConflictException() : IOException("The profile item changed. Reload it before saving again.");

/// <summary>
/// Direct access to the named documents of one profile. Paths are absolute logical names in the registered
/// namespace. A successful commit is durable and visible to other clients before it returns.
/// </summary>
public interface IProfileDocuments
{
    /// <summary>Reads the current document, or null when it does not exist.</summary>
    ProfileDocument? Get(string path);

    /// <summary>Loads documents by ID in input order. Missing items have a null result.</summary>
    IReadOnlyList<ProfileDocument?> GetMany(IReadOnlyList<string> paths) => paths.Select(Get).ToArray();

    /// <summary>Lists all documents below a directory prefix, recursively. The prefix ends in a separator.</summary>
    IReadOnlyList<ProfileDocument> List(string prefix);

    /// <summary>Returns JSON documents matching every predicate beneath a directory prefix.</summary>
    IReadOnlyList<ProfileDocument> Query(string prefix, params ProfileFilter[] filters)
    {
        foreach (var filter in filters) filter.Validate();
        if (filters.Length == 0) return List(prefix);
        return List(prefix).Where(item =>
        {
            using var json = System.Text.Json.JsonDocument.Parse(item.Content);
            return filters.All(filter => filter.Matches(json.RootElement));
        }).ToArray();
    }

    /// <summary>Applies the whole batch atomically. Returns the new versions in request order, null for deletes.</summary>
    IReadOnlyList<string?> Commit(IReadOnlyList<ProfileChange> changes);

    /// <summary>Gets one item's metadata without opening a stream.</summary>
    ProfileFileInfo? Stat(string path) => Get(path) is { } item ? Describe(item) : null;

    /// <summary>Lists names and stamps under the prefix.</summary>
    IReadOnlyList<ProfileFileInfo> ListMetadata(string prefix) => List(prefix).Select(Describe).ToArray();

    private static ProfileFileInfo Describe(ProfileDocument item)
        => new(item.Path, item.Content.LongLength, item.ModifiedUtc, item.Version);
}
