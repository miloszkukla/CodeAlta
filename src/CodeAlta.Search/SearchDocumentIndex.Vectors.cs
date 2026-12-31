using System.Globalization;
using System.Runtime.InteropServices;
using CodeAlta.Catalog.Memory;
using CodeAlta.Core.Storage;

namespace CodeAlta.Search;

internal sealed partial class SearchDocumentIndex
{
    private sealed record Vector(string Hash, float Scale, byte[] Codes);
    private sealed record Delta(long Sequence, long[] Touched, long VectorSet, string[] Hashes);

    private string SetPath(long id) => Prefix("sets") + id.ToString(CultureInfo.InvariantCulture);
    private string VectorFolder(long id) => Path.Combine("vectors", id.ToString(CultureInfo.InvariantCulture));
    private string VectorPath(long id, string hash) => Prefix(VectorFolder(id)) + hash;

    internal IReadOnlyList<SearchVectorSet> Sets() => Query<SearchVectorSet>("sets").OrderBy(s => s.Id).ToArray();

    private SearchVectorSet? ActiveSet() => Sets().LastOrDefault(s => s.State == SearchVectorSetState.Active);

    internal SearchVectorSet OpenSet(SearchVectorSetIdentity identity, CancellationToken token)
        => Write(batch =>
        {
            var sets = Sets();
            var found = sets.LastOrDefault(s => s.Identity == identity);
            if (found is { State: SearchVectorSetState.Active })
            {
                RemoveReplaced(batch, sets, found);
                return found;
            }

            var state = sets.Any(s => s.State == SearchVectorSetState.Active) ? SearchVectorSetState.Building : SearchVectorSetState.Active;
            if (found?.State == state) return found;
            var set = found is null ? new SearchVectorSet(++batch.Head.NextId, identity, state, DateTimeOffset.UtcNow)
                : found with { State = state };
            batch.Save(SetPath(set.Id), set);
            return set;
        }, token);

    internal bool Activate(long id, bool onlyWhenComplete, CancellationToken token)
        => Write(batch =>
        {
            var sets = Sets();
            if (sets.FirstOrDefault(s => s.Id == id) is not { } found) return false;
            if (found.State == SearchVectorSetState.Active) return true;
            if (onlyWhenComplete && Coverage(id, null).Coverage.Ratio < 1) return false;
            foreach (var active in sets.Where(s => s.State == SearchVectorSetState.Active))
                batch.Save(SetPath(active.Id), active with { State = SearchVectorSetState.Retired });
            batch.Save(SetPath(id), found with { State = SearchVectorSetState.Active });
            RemoveReplaced(batch, sets, found);
            return true;
        }, token);

    private void RemoveReplaced(Batch batch, IReadOnlyList<SearchVectorSet> sets, SearchVectorSet active)
    {
        foreach (var set in sets)
            if (set.Id != active.Id && set.Identity.Model.Equals(active.Identity.Model, StringComparison.OrdinalIgnoreCase))
                RemoveSet(batch, set.Id);
    }

    private void RemoveSet(Batch batch, long id)
    {
        batch.Delete(SetPath(id));
        foreach (var vector in documents.ListMetadata(Prefix(VectorFolder(id)))) batch.Delete(vector.Path);
    }

    internal bool DeleteSet(long id, CancellationToken token)
        => Write(batch =>
        {
            if (documents.Stat(SetPath(id)) is null) return false;
            RemoveSet(batch, id);
            return true;
        }, token);

    internal int PutVectors(long setId, IReadOnlyList<SearchVectorInput> vectors, CancellationToken token)
        => Write(batch =>
        {
            var set = Get<SearchVectorSet>(SetPath(setId)) ?? throw new ArgumentException($"There is no vector set {setId}.", nameof(setId));
            var dimensions = set.Identity.Dimensions;
            var codes = new sbyte[dimensions];
            batch.VectorSet = setId;
            foreach (var input in vectors)
            {
                if (input.Vector.Length != dimensions)
                    throw new ArgumentException($"A vector has {input.Vector.Length} values instead of {dimensions}.", nameof(vectors));
                var hash = Convert.ToHexString(input.EmbedHash);
                var scale = SearchVectorKernels.Quantize(input.Vector.Span, codes);
                batch.Save(VectorPath(setId, hash), new Vector(hash, scale, MemoryMarshal.AsBytes(codes.AsSpan()).ToArray()));
                batch.Hashes.Add(hash);
            }
            return vectors.Count;
        }, token);

    private HashSet<string> Embedded(long setId)
        => documents.ListMetadata(Prefix(VectorFolder(setId))).Select(d => Path.GetFileName(d.Path)).ToHashSet(StringComparer.Ordinal);

    internal SearchScopeCoverage Coverage(long setId, SearchScope? scope)
    {
        var embedded = Embedded(setId);
        var items = (scope is null ? Query<Item>("items") : Items(scope)).ToArray();
        SearchVectorCoverage Measure(IEnumerable<Item> group)
        {
            long count = 0, covered = 0;
            foreach (var link in group.SelectMany(i => i.Chunks))
            {
                count++;
                if (embedded.Contains(link.Hash)) covered++;
            }
            return new(count, covered);
        }

        return new(Measure(items), scope is null ? [] : items.Where(i => i.Info.Kind == SearchKind.Message)
            .GroupBy(i => DateOnly.FromDateTime(i.Info.At.LocalDateTime)).OrderByDescending(g => g.Key)
            .Take(400).Select(g => (g.Key, Measure(g))).ToArray());
    }

    internal IReadOnlyList<SearchEmbeddingWork> Missing(long setId, int limit)
    {
        var embedded = Embedded(setId);
        var missing = Query<Item>("items")
            .OrderByDescending(i => SearchNames.CatalogKinds.Contains(i.Info.Kind)).ThenByDescending(i => i.Info.At)
            .ThenBy(i => i.Chunks.FirstOrDefault()?.Id).SelectMany(i => i.Chunks)
            .Where(c => !embedded.Contains(c.Hash)).Take(limit).DistinctBy(c => c.Hash).Select(c => ChunkPath(c.Id));
        return Many<Chunk>(missing).Select(c => new SearchEmbeddingWork(c.Id, Convert.FromHexString(c.Hash), c.EmbedTitle, c.Text))
            .OrderBy(c => c.Title.Length + c.Text.Length).ToArray();
    }

    internal int Compact(CancellationToken token)
        => Write(batch =>
        {
            var used = Query<Item>("items").SelectMany(item => item.Chunks).Select(c => c.Hash).ToHashSet(StringComparer.Ordinal);
            foreach (var vector in documents.ListMetadata(Prefix("vectors")))
                if (!used.Contains(Path.GetFileName(vector.Path))) batch.Delete(vector.Path);
            return batch.Changes.Count;
        }, token);

    private static SearchVectorRowInfo RowInfo(IndexedItem info)
        => new(info.Kind, info.Role, info.At, info.SpaceId, info.ProjectId, info.SessionId,
            info.Kind == SearchKind.Memory ? MemoryTaxonomy.TryExtractScopeKeyFromRef(info.Ref) : null);

    internal SearchVectorLoad? Load(long? setId)
    {
        var head = Get<Head>(HeadPath);
        var set = setId is null ? ActiveSet() : Get<SearchVectorSet>(SetPath(setId.Value));
        if (head is null || set is null) return null;
        var dimensions = set.Identity.Dimensions;
        var index = new SearchVectorIndex(dimensions, (int)Math.Min(head.Chunks, int.MaxValue / dimensions));
        var vectors = Query<Vector>(VectorFolder(set.Id)).ToDictionary(v => v.Hash, StringComparer.Ordinal);
        foreach (var item in Query<Item>("items"))
        {
            var info = RowInfo(item.Info);
            foreach (var chunk in item.Chunks)
                if (vectors.TryGetValue(chunk.Hash, out var vector) && vector.Codes.Length == dimensions)
                    index.Add(chunk.Id, MemoryMarshal.Cast<byte, sbyte>(vector.Codes.AsSpan()), vector.Scale, info);
        }
        return new(set, index, head.Epoch, head.Cursor, head.Chunks);
    }

    // One small delta per transaction lets open windows refresh their vector index without loading
    // all embeddings on each query. Changes to a shared hash affect every chunk with that hash.
    private void LogChanges(Batch batch)
    {
        var count = batch.Touched.Count + batch.Hashes.Count;
        if (count == 0) return;
        var cursor = batch.Head.Cursor += count;
        batch.Save(Prefix("changes") + cursor.ToString(CultureInfo.InvariantCulture),
            new Delta(cursor, batch.Touched.ToArray(), batch.VectorSet, batch.Hashes.ToArray()), "");
        if (cursor - batch.Head.Floor > SearchIndexStore.KeptChanges + 1000)
            Prune(batch, cursor - SearchIndexStore.KeptChanges);
    }

    private void Prune(Batch batch, long through)
    {
        through = Math.Min(batch.Head.Cursor, through);
        foreach (var row in documents.Query(Prefix("changes"), new ProfileFilter("Sequence", through, ProfileComparison.AtMost)))
            batch.Delete(row.Path);
        batch.Head.Floor = Math.Max(batch.Head.Floor, through);
    }

    internal void Prune(long through, CancellationToken token)
        => Write(batch =>
        {
            Prune(batch, through);
            return 0;
        }, token);

    internal SearchVectorChanges ReadChanges(long setId, string epoch, long since, int maxChanges)
    {
        var head = Get<Head>(HeadPath) ?? new Head();
        var active = ActiveSet();
        var result = new SearchVectorChanges { Active = active, Cursor = head.Cursor, Chunks = head.Chunks };
        if (active is null || active.Id != setId || head.Epoch != epoch || since < head.Floor || since > head.Cursor || head.Cursor - since > maxChanges)
            return result with { Reload = active is not null };
        if (since == head.Cursor) return result;

        var changes = Query<Delta>("changes", new ProfileFilter("Sequence", since, ProfileComparison.Greater),
            new ProfileFilter("Sequence", head.Cursor, ProfileComparison.AtMost)).ToArray();
        if (changes.Sum(d => d.Touched.LongLength + d.Hashes.LongLength) != head.Cursor - since)
            return result with { Reload = true }; // A concurrent prune removed one or more deltas.
        var touched = changes.SelectMany(d => d.Touched).ToHashSet();
        var chunks = Many<Chunk>(touched.Select(ChunkPath)).ToDictionary(c => c.Id);
        var hashes = changes.Where(d => d.VectorSet == setId).SelectMany(d => d.Hashes).ToHashSet(StringComparer.Ordinal);
        foreach (var page in hashes.Chunk(128))
        {
            var filter = new ProfileFilter("Hash", string.Join(' ', page), ProfileComparison.SearchAny);
            foreach (var chunk in Query<Chunk>("chunks", filter))
            {
                if (!hashes.Contains(chunk.Hash)) continue;
                touched.Add(chunk.Id);
                chunks[chunk.Id] = chunk;
            }
        }

        var vectors = Many<Vector>(chunks.Values.Select(c => VectorPath(setId, c.Hash))).ToDictionary(v => v.Hash, StringComparer.Ordinal);
        var rows = new List<SearchVectorRow>();
        foreach (var chunk in chunks.Values)
            if (vectors.TryGetValue(chunk.Hash, out var vector) && vector.Codes.Length == active.Identity.Dimensions)
                rows.Add(new(chunk.Id, vector.Scale, MemoryMarshal.Cast<byte, sbyte>(vector.Codes.AsSpan()).ToArray(), RowInfo(chunk.Info)));
        return result with { Touched = touched.ToArray(), Rows = rows };
    }
}
