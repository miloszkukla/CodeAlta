using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodeAlta.Catalog;
using CodeAlta.Core.Storage;

namespace CodeAlta.Artifacts;

// The manifest fields and the searchable terms share a single document at each location.
// A revision on the catalog makes a complete replacement atomic with respect to incremental edits.
internal sealed partial class ArtifactCatalogDocuments(IProfileDocuments documents, string databasePath)
{
    private sealed record Catalog(int SchemaVersion, long Revision);
    private sealed record Copy(ArtifactCatalogItem Item, string Terms);

    [JsonSerializable(typeof(Catalog))]
    [JsonSerializable(typeof(Copy))]
    private sealed partial class CatalogJson : JsonSerializerContext;

    private readonly string _head = Path.Combine(databasePath, "artifact-catalog", "head");
    private readonly string _copies = Path.Combine(databasePath, "artifact-catalog", "copies") + Path.DirectorySeparatorChar;

    // A profile may be opened at different roots on two clients. Store its managed locations
    // relative to that root, while keeping physical repository locations unchanged.
    private const string ProfilePrefix = "profile://";
    private readonly string? _root = ProfileDocuments.RegisteredRoot(databasePath);

    private string StorePath(string path)
        => _root is not null && Path.IsPathFullyQualified(path) && ProfileDocuments.RegisteredRoot(path) == _root
            ? ProfilePrefix + Path.GetRelativePath(_root, path).Replace(Path.DirectorySeparatorChar, '/')
            : path;

    private string LocalPath(string path)
    {
        if (_root is null || !path.StartsWith(ProfilePrefix, StringComparison.Ordinal)) return path;
        var full = Path.GetFullPath(path[ProfilePrefix.Length..], _root);
        if (StorePath(full) != path) throw new InvalidDataException("Invalid stored artifact location.");
        return full;
    }

    private string Location(string key) => _copies + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    private static Catalog ReadCatalog(ProfileDocument? row)
    {
        if (row is null) return new(0, 0);
        var catalog = JsonSerializer.Deserialize(row.Content, CatalogJson.Default.Catalog) ?? throw new InvalidDataException("Invalid artifact catalog.");
        if (catalog.SchemaVersion > ArtifactCatalogStore.SchemaVersion)
            throw new ApplicationDatabaseNewerVersionException(ArtifactCatalogStore.Owner, catalog.SchemaVersion, ArtifactCatalogStore.SchemaVersion);
        return catalog;
    }

    internal void Migrate(CancellationToken token)
        => Apply([], [], replaceAll: false, token);

    internal bool IsConsistent()
        => ReadCatalog(documents.Get(_head)).SchemaVersion == ArtifactCatalogStore.SchemaVersion;

    internal void Apply(IReadOnlyList<ArtifactCatalogItem> upserts, IReadOnlyList<string> removals, bool replaceAll, CancellationToken token)
    {
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var row = documents.Get(_head);
            var catalog = ReadCatalog(row);
            var changes = new Dictionary<string, ProfileChange>(StringComparer.Ordinal);
            if (replaceAll || catalog.SchemaVersion != ArtifactCatalogStore.SchemaVersion)
            {
                foreach (var old in documents.ListMetadata(_copies))
                    changes[old.Path] = new(old.Path, null, old.Version);
            }
            else if (upserts.Count == 0 && removals.Count == 0) return;

            foreach (var key in removals)
            {
                var path = Location(StorePath(key));
                changes[path] = new(path, null);
            }

            foreach (var item in upserts)
            {
                var stored = item with
                {
                    LocationKey = StorePath(item.LocationKey),
                    LocalPath = item.LocalPath is null ? null : StorePath(item.LocalPath),
                };
                var path = Location(stored.LocationKey);
                var text = $"{item.Title} {item.Description} {item.Type} {string.Join(' ', item.Labels)} {item.ProjectName}";
                var copy = new Copy(stored, string.Join(' ', Words(text, int.MaxValue)));
                changes[path] = new(path, JsonSerializer.SerializeToUtf8Bytes(copy, CatalogJson.Default.Copy), Json: true);
            }

            var next = new Catalog(ArtifactCatalogStore.SchemaVersion, catalog.Revision + 1);
            var head = new ProfileChange(_head, JsonSerializer.SerializeToUtf8Bytes(next, CatalogJson.Default.Catalog), row?.Version ?? "", Json: true);
            token.ThrowIfCancellationRequested();
            try
            {
                documents.Commit([head, .. changes.Values]);
                return;
            }
            catch (ProfileConflictException) when (attempt < 7)
            {
                // Re-read the revision and the set of locations for a concurrent replacement.
            }
        }
    }

    private IEnumerable<Copy> Copies(params ProfileFilter[] filters)
    {
        foreach (var row in documents.Query(_copies, filters))
        {
            var copy = JsonSerializer.Deserialize(row.Content, CatalogJson.Default.Copy) ?? throw new InvalidDataException("Invalid artifact catalog item.");
            var item = copy.Item;
            var local = item with
            {
                LocationKey = LocalPath(item.LocationKey),
                LocalPath = item.LocalPath is null ? null : LocalPath(item.LocalPath),
            };
            yield return copy with { Item = local };
        }
    }

    internal Dictionary<string, string> ReadStamps(string scope)
        => Copies(new ProfileFilter("Item.Scope", scope)).ToDictionary(c => c.Item.LocationKey, c => c.Item.Stamp, StringComparer.Ordinal);

    internal ArtifactCatalogResult Query(ArtifactCatalogQuery query)
    {
        var words = Words(query.Text, 16);
        if (words.Count == 0 && !string.IsNullOrWhiteSpace(query.Text)) return new([], false);
        var filters = new List<ProfileFilter>();
        if (words.Count != 0) filters.Add(new("Terms", string.Join(' ', words) + "*", ProfileComparison.Search));
        if (query.ProjectId is not null) filters.Add(new("Item.ProjectId", query.ProjectId));
        if (query.Scope is not null) filters.Add(new("Item.Scope", query.Scope));
        if (query.Label is not null) filters.Add(new("Item.Labels", query.Label));
        if (query.Type is not null) filters.Add(new("Item.Type", query.Type));
        var folder = query.Folder is null ? null : Path.TrimEndingDirectorySeparator(query.Folder);
        // The root itself can contain both managed and physical folders.
        if (folder is not null && folder != _root) filters.Add(new("Item.LocalPath", StorePath(folder), ProfileComparison.StartsWith));

        var limit = Math.Clamp(query.Limit, 1, 10_000);
        var copies = Copies(filters.ToArray()).Where(c => folder is null || c.Item.LocalPath == folder
            || c.Item.LocalPath?.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.Ordinal) == true);
        var matches = copies.Select(c => (c.Item, Score: Score(c.Terms, words))).Where(c => c.Score >= 0)
            .OrderByDescending(c => c.Score).ThenBy(c => c.Item.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.Item.LocationKey, StringComparer.Ordinal).Select(c => c.Item).Take(limit + 1).ToList();
        var truncated = matches.Count > limit;
        if (truncated) matches.RemoveAt(limit);
        return new(matches, truncated);
    }

    // Match on whole words except the one still being typed. Normalize accents as the local FTS5 tokenizer does.
    private static IReadOnlyList<string> Words(string? text, int limit)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var normalized = new StringBuilder(text.Length);
        foreach (var c in text.Normalize(NormalizationForm.FormD))
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) normalized.Append(char.ToLowerInvariant(c));
        return ArtifactCatalogStore.Words(normalized.ToString(), limit);
    }

    private static int Score(string terms, IReadOnlyList<string> words)
    {
        if (words.Count == 0) return 0;
        var tokens = terms.Split(' ');
        var score = 0;
        for (var i = 0; i < words.Count; i++)
        {
            var count = tokens.Count(w => i == words.Count - 1 ? w.StartsWith(words[i], StringComparison.Ordinal) : w == words[i]);
            if (count == 0) return -1;
            score += count;
        }
        return score;
    }
}
