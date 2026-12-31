using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using CodeAlta.Catalog.Memory;
using CodeAlta.Core.Storage;

namespace CodeAlta.Search;

// Sources, items, chunks, activity, vector sets and vectors are independently addressable documents.
// The head is a compare-and-swap fence for a whole indexing transaction, including removal of stale
// chunks and advancement of the source cursor. Concurrent indexers retry against the winning version.
internal sealed partial class SearchDocumentIndex(IProfileDocuments documents, string root)
{
    private sealed class Head
    {
        public string Epoch { get; set; } = Guid.NewGuid().ToString("N");
        public long Revision { get; set; }
        public long NextId { get; set; }
        public long Chunks { get; set; }
        public long Cursor { get; set; }
        public long Floor { get; set; }
    }

    private sealed record Link(long Id, string Hash);
    private sealed record Item(IndexedItem Info, string Source, byte[] Hash, Link[] Chunks);
    private sealed record Chunk(long Id, IndexedItem Info, string Text, string EmbedTitle, string Hash, string Terms);

    [JsonSerializable(typeof(Head))]
    [JsonSerializable(typeof(SearchSourceState))]
    [JsonSerializable(typeof(Item))]
    [JsonSerializable(typeof(Chunk))]
    [JsonSerializable(typeof(SearchVectorSet))]
    [JsonSerializable(typeof(Vector))]
    [JsonSerializable(typeof(Delta))]
    [JsonSerializable(typeof(Activity))]
    private sealed partial class SearchJson : JsonSerializerContext;

    private static JsonTypeInfo<T> Type<T>() => (JsonTypeInfo<T>)SearchJson.Default.GetTypeInfo(typeof(T))!;

    private static T Decode<T>(ProfileDocument row) where T : class
        => JsonSerializer.Deserialize(row.Content, Type<T>()) ?? throw new InvalidDataException("A search document was empty.");

    private T? Get<T>(string path) where T : class => documents.Get(path) is { } row ? Decode<T>(row) : null;

    private IEnumerable<T> Many<T>(IEnumerable<string> paths) where T : class
        => documents.GetMany(paths.Distinct(StringComparer.Ordinal).ToArray()).OfType<ProfileDocument>().Select(Decode<T>);

    private string Prefix(string folder) => Path.Combine(root, folder) + Path.DirectorySeparatorChar;
    private string HeadPath => Path.Combine(root, "head");
    private string SourcePath(string key) => Prefix("sources") + Convert.ToHexString(SearchText.Hash(key));
    private string ItemPath(long id) => Prefix("items") + id.ToString(CultureInfo.InvariantCulture);
    private string ChunkPath(long id) => Prefix("chunks") + id.ToString(CultureInfo.InvariantCulture);

    private IEnumerable<T> Query<T>(string folder, params ProfileFilter[] filters) where T : class
        => documents.Query(Prefix(folder), filters).Select(Decode<T>);

    private static ProfileChange Put<T>(string path, T data, string? version = null)
        => new(path, JsonSerializer.SerializeToUtf8Bytes(data, Type<T>()), version, Json: true);

    private sealed class Batch(Head head)
    {
        internal Head Head { get; } = head;
        internal Dictionary<string, ProfileChange> Changes { get; } = new(StringComparer.Ordinal);
        internal HashSet<long> Touched { get; } = [];
        internal HashSet<string> Hashes { get; } = new(StringComparer.Ordinal);
        internal long VectorSet { get; set; }

        internal void Save<T>(string path, T value, string? version = null) => Changes[path] = Put(path, value, version);
        internal void Delete(string path) => Changes[path] = new(path, null);
    }

    private T Write<T>(Func<Batch, T> operation, CancellationToken token)
    {
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var snapshot = documents.Get(HeadPath);
            var batch = new Batch(snapshot is null ? new Head() : Decode<Head>(snapshot));
            var result = operation(batch);
            if (batch.Changes.Count == 0) return result;
            batch.Head.Revision++;
            LogChanges(batch);
            token.ThrowIfCancellationRequested();
            try
            {
                documents.Commit([Put(HeadPath, batch.Head, snapshot?.Version ?? ""), .. batch.Changes.Values]);
                return result;
            }
            catch (ProfileConflictException) when (attempt < 7)
            {
                // A competing transaction committed between the read and write.
            }
        }
    }

    internal long ContentVersion => Get<Head>(HeadPath)?.Cursor ?? 0;

    internal void Clear(CancellationToken token)
        => Write(batch =>
        {
            foreach (var row in documents.ListMetadata(root + Path.DirectorySeparatorChar))
                if (row.Path != HeadPath) batch.Delete(row.Path);
            batch.Head.Epoch = Guid.NewGuid().ToString("N");
            batch.Head.Chunks = 0;
            batch.Head.Floor = ++batch.Head.Cursor;
            return 0;
        }, token);

    internal SearchSourceState? Source(string key) => Get<SearchSourceState>(SourcePath(key));

    internal IReadOnlyList<SearchSourceState> Sources(string prefix)
        => Query<SearchSourceState>("sources", prefix.Length == 0 ? [] : [new("Key", prefix, ProfileComparison.StartsWith)])
            .Where(s => s.Key.StartsWith(prefix, StringComparison.Ordinal)).ToArray();

    internal IReadOnlyList<SearchSourceSummary> Summarize()
        => Sources("").GroupBy(s => s.Key.Split(':', 2)[0], StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new SearchSourceSummary(g.Key, g.LongCount(), g.Max(s => s.CheckedAt), g.LongCount(s => s.Error is not null),
                g.Where(s => s.Error is not null).MaxBy(s => s.CheckedAt)?.Error)).ToArray();

    internal void SaveSource(SearchSourceState source, CancellationToken token)
        => Write(batch =>
        {
            batch.Save(SourcePath(source.Key), source);
            return 0;
        }, token);

    // Stable ids let both reference lookups and ranked batches use direct multi-gets. Ref is checked
    // on write so a hash collision cannot replace a different item.
    private static long ItemId(string reference) => BinaryPrimitives.ReadInt64LittleEndian(SearchText.Hash(reference)) & long.MaxValue;

    internal int Apply(SearchSourceUpdate update, CancellationToken token)
        => Write(batch =>
        {
            var key = update.Source.Key;
            batch.Save(SourcePath(key), update.Source);
            var incoming = update.Documents.DistinctBy(d => d.Ref, StringComparer.Ordinal).ToArray();
            var removed = update.Removed.ToHashSet(StringComparer.Ordinal);
            var refs = incoming.Select(d => d.Ref).Concat(removed).Distinct(StringComparer.Ordinal).ToDictionary(ItemId);
            var existing = Many<Item>(refs.Keys.Select(ItemPath)).ToDictionary(i => i.Info.Id);
            if (existing.Values.Any(i => refs[i.Info.Id] != i.Info.Ref)) throw new InvalidDataException("Duplicate search item id.");
            if (update.Complete)
            {
                foreach (var old in BySource(key))
                    if (!refs.ContainsKey(old.Info.Id)) DeleteItem(batch, old);
            }

            foreach (var reference in removed)
                if (existing.TryGetValue(ItemId(reference), out var old)) DeleteItem(batch, old);

            var written = 0;
            foreach (var document in incoming)
            {
                token.ThrowIfCancellationRequested();
                if (removed.Contains(document.Ref)) continue;
                var id = ItemId(document.Ref);
                var info = new IndexedItem(id, document.Kind, document.Ref, document.Title, document.At, document.SpaceId,
                    document.ProjectId, document.SessionId, document.RunId, document.Role, document.Extra);
                var hash = SearchText.Hash(document.Title + "\0" + document.Text + "\0" + document.EmbeddingTitle);
                existing.TryGetValue(id, out var item);
                if (item is not null && item.Hash.AsSpan().SequenceEqual(hash))
                {
                    if (item.Info != info || item.Source != key) UpdateInfo(batch, item, info, key);
                    continue;
                }

                if (item is not null) DeleteItem(batch, item);
                var title = document.EmbeddingTitle ?? document.Title;
                var links = new List<Link>();
                foreach (var text in SearchText.Chunk(document.Text))
                {
                    var link = new Link(++batch.Head.NextId, Convert.ToHexString(SearchText.Hash(title + "\0" + text)));
                    var chunk = new Chunk(link.Id, info, text, title, link.Hash, IndexTerms(info.Title, text));
                    batch.Save(ChunkPath(chunk.Id), chunk, "");
                    batch.Touched.Add(chunk.Id);
                    links.Add(link);
                }

                batch.Head.Chunks += links.Count;
                batch.Save(ItemPath(id), new Item(info, key, hash, links.ToArray()));
                written++;
            }

            return written;
        }, token);

    private IEnumerable<Item> BySource(string source)
        => Query<Item>("items", new ProfileFilter("Source", source)).Where(i => i.Source == source);

    private void UpdateInfo(Batch batch, Item item, IndexedItem info, string source)
    {
        batch.Save(ItemPath(info.Id), item with { Info = info, Source = source });
        foreach (var chunk in Many<Chunk>(item.Chunks.Select(c => ChunkPath(c.Id))))
        {
            batch.Save(ChunkPath(chunk.Id), chunk with { Info = info, Terms = IndexTerms(info.Title, chunk.Text) });
            batch.Touched.Add(chunk.Id);
        }
    }

    private void DeleteItem(Batch batch, Item item)
    {
        batch.Delete(ItemPath(item.Info.Id));
        batch.Head.Chunks -= item.Chunks.Length;
        foreach (var chunk in item.Chunks)
        {
            batch.Delete(ChunkPath(chunk.Id));
            batch.Touched.Add(chunk.Id);
        }
    }

    internal void DeleteSources(IReadOnlyList<string> keys, CancellationToken token)
        => Write(batch =>
        {
            foreach (var key in keys.Distinct(StringComparer.Ordinal))
            {
                batch.Delete(SourcePath(key));
                foreach (var item in BySource(key)) DeleteItem(batch, item);
            }
            return 0;
        }, token);

    internal int DeleteContent(string? project, string? space, CancellationToken token)
        => Write(batch =>
        {
            var count = 0;
            foreach (var item in Query<Item>("items"))
            {
                if ((project is null || !project.Equals(item.Info.ProjectId, StringComparison.OrdinalIgnoreCase))
                    && (space is null || !space.Equals(item.Info.SpaceId, StringComparison.OrdinalIgnoreCase))) continue;
                if (item.Info.SessionId is { } session) batch.Delete(SourcePath("journal:" + session));
                DeleteItem(batch, item);
                count++;
            }
            return count;
        }, token);

    internal IReadOnlyDictionary<string, string> SessionTitles()
        => Query<Item>("items", new ProfileFilter("Info.Kind", (int)SearchKind.Session))
            .Where(i => i.Info.SessionId is not null).ToDictionary(i => i.Info.SessionId!, i => i.Info.Title, StringComparer.Ordinal);

    internal void Retitle(string session, string title, CancellationToken token)
        => Write(batch =>
        {
            foreach (var item in Query<Item>("items", new ProfileFilter("Info.SessionId", session)))
                if (item.Info.SessionId == session) UpdateInfo(batch, item, item.Info with { Title = title }, item.Source);
            return 0;
        }, token);

    internal IReadOnlyDictionary<long, IndexedItem> GetItems(IReadOnlyCollection<long> ids)
        => Many<Item>(ids.Select(ItemPath)).ToDictionary(item => item.Info.Id, item => item.Info);

    internal IReadOnlyDictionary<long, (long ItemId, string Text)> GetChunks(IReadOnlyCollection<long> ids)
        => Many<Chunk>(ids.Select(ChunkPath)).ToDictionary(chunk => chunk.Id, chunk => (chunk.Info.Id, chunk.Text));

    internal (IndexedItem Item, string Text)? GetItem(string reference)
    {
        if (Get<Item>(ItemPath(ItemId(reference))) is not { } item || item.Info.Ref != reference) return null;
        var chunks = Many<Chunk>(item.Chunks.Select(c => ChunkPath(c.Id)));
        return (item.Info, string.Join("\n\n", chunks.Select(c => c.Text)));
    }

    internal IReadOnlyList<(IndexedItem Item, string Text)> ListItems(SearchScope scope, int limit)
    {
        var items = Items(scope).OrderByDescending(i => i.Info.At).ThenBy(i => i.Info.Title, StringComparer.OrdinalIgnoreCase).Take(limit).ToArray();
        var starts = Many<Chunk>(items.Where(i => i.Chunks.Length != 0).Select(i => ChunkPath(i.Chunks[0].Id)))
            .ToDictionary(c => c.Info.Id, c => c.Text[..Math.Min(400, c.Text.Length)]);
        return items.Select(i => (i.Info, starts.GetValueOrDefault(i.Info.Id, ""))).ToArray();
    }

    private static IEnumerable<ProfileFilter> Filters(SearchScope scope)
    {
        if (scope.Kinds is { Count: 1 }) yield return new("Info.Kind", (int)scope.Kinds.First());
        if (scope.SessionId is { } session) yield return new("Info.SessionId", session);
        if (scope.Role != SearchRole.None) yield return new("Info.Role", (int)scope.Role);
    }

    private IEnumerable<Item> Items(SearchScope scope)
        => Query<Item>("items", Filters(scope).ToArray()).Where(item => Matches(item.Info, scope));

    // The full scope is enforced even for providers with case-insensitive indexes. In particular,
    // a memory hit must belong to a scope explicitly authorized by the caller.
    private static bool Matches(IndexedItem item, SearchScope scope)
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        if (scope.Kinds is not null && !scope.Kinds.Contains(item.Kind)
            || scope.SessionId is not null && scope.SessionId != item.SessionId
            || scope.ExceptSessionId is not null && scope.ExceptSessionId == item.SessionId
            || scope.Role != SearchRole.None && scope.Role != item.Role
            || item.At < scope.Since || item.At > scope.Until
            || scope.Spaces is { Count: 0 }
            || item.ProjectId is not null && scope.ExcludedProjects?.Contains(item.ProjectId, comparer) == true
            || item.SpaceId is not null && scope.ExcludedSpaces?.Contains(item.SpaceId, comparer) == true) return false;

        if (item.Kind == SearchKind.Memory)
            return MemoryTaxonomy.TryExtractScopeKeyFromRef(item.Ref) is { } key
                && scope.AuthorizedMemoryScopeKeys?.Contains(key, StringComparer.Ordinal) == true;

        if (scope.SpaceId is not null && item.SpaceId is not null && !comparer.Equals(scope.SpaceId, item.SpaceId)) return false;
        if (scope.Spaces is not null && (item.SpaceId is null || !scope.Spaces.Contains(item.SpaceId, comparer))) return false;
        if (scope.ProjectId is not null) return comparer.Equals(scope.ProjectId, item.ProjectId);
        return scope.Projects is null || (item.ProjectId is null ? !scope.RequireProject : scope.Projects.Contains(item.ProjectId, comparer));
    }

    internal SearchIndexCounts Count(SearchScope scope, DateTimeOffset? since)
    {
        var items = Items(scope).ToArray();
        var content = items.Where(i => SearchNames.ContentKinds.Contains(i.Info.Kind)).ToArray();
        return new SearchIndexCounts
        {
            Items = items.GroupBy(i => i.Info.Kind).ToDictionary(g => g.Key, g => g.LongCount()),
            Chunks = items.Sum(i => i.Chunks.LongLength),
            Sessions = items.Select(i => i.Info.SessionId).OfType<string>().Distinct(StringComparer.Ordinal).LongCount(),
            Projects = content.Where(i => i.Info.ProjectId is not null).GroupBy(i => i.Info.ProjectId!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.LongCount(), StringComparer.OrdinalIgnoreCase),
            Days = items.Where(i => i.Info.Kind == SearchKind.Message && i.Info.Role is SearchRole.User or SearchRole.Agent)
                .GroupBy(i => DateOnly.FromDateTime(i.Info.At.LocalDateTime)).OrderByDescending(g => g.Key).Take(400)
                .Select(g => (g.Key, g.LongCount())).ToArray(),
            Recent = since is null ? 0 : content.LongCount(i => i.Info.At >= since),
        };
    }
}
