using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Core.Storage;

namespace CodeAlta.Catalog;

// A session list never needs the provider's context or the user's pending prompt contents.
// Keep those in a separate document, written atomically with the short projection.
internal sealed record SessionListDocument(AgentSessionCacheProjection Projection, SessionViewJournalHeader? Header, bool HeaderRead)
{
    internal AgentSessionCacheProjection ToProjection(JournalDocumentPaths paths)
        => Projection with { JournalPath = paths.Resolve(Projection.JournalPath), JournalHeaderJson = Header?.ToJson() };
}

internal sealed record SessionDetailDocument(string SessionId, AgentSessionCacheFileStamp Stamp, AgentSessionState? State,
    JsonElement? LocalState, bool LocalStateKnown)
{
    internal string? ReadState() => LocalStateKnown ? LocalState?.GetRawText() ?? "null" : null;

    internal SessionDetailDocument WithState(string? json) => this with
    {
        LocalStateKnown = json is not null,
        LocalState = json is null or "null" ? null : JsonSerializer.Deserialize(json, CatalogDocumentJsonContext.Default.JsonElement),
    };
}

internal sealed partial class SessionJournalSqliteCache
{
    // Both stores share the projection and journal readers. Only the document store takes this path.
    private sealed class DocumentCache(SessionJournalSqliteCache cache, IApplicationDatabase database)
    {
        private readonly JournalDocumentPaths _paths = new(database);
        private readonly CatalogDocuments<SessionListDocument> _rows =
            new(database, "session-projections", CatalogDocumentJsonContext.Default.SessionListDocument);
        private readonly CatalogDocuments<SessionDetailDocument> _details =
            new(database, "session-details", CatalogDocumentJsonContext.Default.SessionDetailDocument);

        private static string Key(string id) => id.Trim().ToUpperInvariant();

        internal async Task<AgentSessionCacheProjection?> GetAsync(string id, AgentSessionCacheProjectionContext context, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (_rows.Get(Key(id)) is not { } row) return null;
            return await ProjectAsync(row, context, withState: true, token).ConfigureAwait(false);
        }

        internal async Task<IReadOnlyDictionary<string, AgentSessionCacheProjection>> GetManyAsync(
            IReadOnlyList<string> ids, AgentSessionCacheProjectionContext context, CancellationToken token)
        {
            var result = new Dictionary<string, AgentSessionCacheProjection>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in _rows.GetMany(ids.Select(Key)))
            {
                token.ThrowIfCancellationRequested();
                if (await ProjectAsync(row, context, withState: false, token).ConfigureAwait(false) is { } projection)
                    result[projection.Summary.SessionId] = projection;
            }
            return result;
        }

        private async Task<AgentSessionCacheProjection?> ProjectAsync(CatalogItem<SessionListDocument> row,
            AgentSessionCacheProjectionContext context, bool withState, CancellationToken token)
        {
            var projection = row.Value.ToProjection(_paths);
            // The path is data from another client. Never use a cache record as an instruction
            // to open a local file or a document outside the configured journal namespace.
            var path = projection.JournalPath;
            if (!IsJournal(context.SessionsRootPath, path)) return null;
            if (TryGetStamp(path) is not { } stamp)
            {
                Remove(row);
                return null;
            }
            if (stamp != projection.Stamp || !row.Value.HeaderRead)
                return await RefreshAsync(path, context, token).ConfigureAwait(false);
            if (withState && Detail(projection)?.State is { } state) projection = projection with { State = state };
            return projection;
        }

        // Compare one metadata inventory with the short projections. A writer may have committed
        // a journal without publishing its projection, or have no cache at all (for example a CLI).
        internal async Task<(List<AgentSessionCacheProjection> Sessions, AgentSessionCacheReconciliationResult Changes)> ScanAsync(
            AgentSessionCacheProjectionContext context, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var root = context.SessionsRootPath;
            var remaining = _rows.Read().ToDictionary(item => item.Path, StringComparer.Ordinal);
            var results = new List<AgentSessionCacheProjection>(remaining.Count);
            var upserted = 0;
            var pruned = 0;
            var progress = remaining.Count == 0 ? cache.RebuildProgress : null;
            var files = !ProfileFile.IsRemote(root) && !Directory.Exists(root) ? Array.Empty<ProfileFileInfo>()
                : ProfileDirectory.EnumerateMetadata(root).Where(file => IsJournal(root, file.Path)).ToArray();
            for (var index = 0; index < files.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var file = files[index];
                var key = Key(Path.GetFileNameWithoutExtension(file.Path));
                remaining.Remove(_rows.PathOf(key), out var row);
                if (row is not null && row.Value.HeaderRead && _paths.Resolve(row.Value.Projection.JournalPath) == file.Path
                    && row.Value.Projection.Stamp == new AgentSessionCacheFileStamp(file.LastWriteTimeUtc, file.Length))
                {
                    results.Add(row.Value.ToProjection(_paths));
                    continue;
                }

                var fresh = await RefreshAsync(file.Path, context, token).ConfigureAwait(false);
                if (fresh is not null)
                {
                    results.Add(fresh);
                    upserted++;
                }
                else if (row is not null && Remove(row)) pruned++;
                progress?.Invoke(index + 1, files.Length);
            }

            foreach (var missing in remaining.Values)
            {
                token.ThrowIfCancellationRequested();
                if (Remove(missing)) pruned++;
            }
            results.Sort(static (left, right) =>
            {
                var byDate = right.Summary.UpdatedAt.CompareTo(left.Summary.UpdatedAt);
                return byDate != 0 ? byDate : NoCaseComparer.Instance.Compare(right.Summary.SessionId, left.Summary.SessionId);
            });
            return (results, new AgentSessionCacheReconciliationResult(upserted + pruned != 0, upserted, pruned));
        }

        private static bool IsJournal(string root, string path)
        {
            if (!path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) || !Path.IsPathFullyQualified(path)) return false;
            var relative = Path.GetRelativePath(root, path);
            return !Path.IsPathRooted(relative) && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                && !relative.StartsWith("traces" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                && ProfileDocuments.For(root) == ProfileDocuments.For(path)
                && AgentSessionFolderFiles.OwnerOf(root, path).Kind == SessionFolderFileKind.Journal;
        }

        private async Task<AgentSessionCacheProjection?> RefreshAsync(string path, AgentSessionCacheProjectionContext context, CancellationToken token)
        {
            if (await context.ProjectSessionFileAsync(path, token).ConfigureAwait(false) is not { } fresh) return null;
            if (await cache.TryHydrateAsync(fresh, token).ConfigureAwait(false) is not { } hydrated) return fresh;
            Publish(hydrated);
            return hydrated.ToProjection();
        }

        internal void Publish(SqliteSessionProjection hydrated)
        {
            var projection = hydrated.ToProjection();
            var summary = projection.Summary;
            var key = Key(summary.SessionId);
            var version = _rows.Store.Stat(_rows.PathOf(key))?.Version;
            if (TryGetStamp(projection.JournalPath) != projection.Stamp) return;
            var preview = !string.IsNullOrWhiteSpace(projection.State?.ProviderSessionId) ? new AgentSessionState
            {
                SessionId = summary.SessionId,
                ProviderSessionId = projection.State.ProviderSessionId,
                ProtocolFamily = summary.ProtocolFamily,
                ProviderKey = summary.ProviderKey,
                UpdatedAt = summary.UpdatedAt,
            } : null;
            var row = new SessionListDocument(projection with
            {
                Summary = summary with { Summary = SummaryPreview(summary.Summary) },
                State = preview,
                JournalHeaderJson = null,
                ContinuesFrom = null,
            }, hydrated.Header, hydrated.HeaderRead);
            var detail = new SessionDetailDocument(summary.SessionId, projection.Stamp, projection.State, null, false)
                .WithState(hydrated.LocalStateJson);
            Save(key, row, detail, version ?? "");
        }

        internal SessionViewStateRow? ReadView(string id, bool withState)
        {
            if (_rows.Get(Key(id)) is not { } item) return null;
            var row = item.Value;
            var projection = row.Projection;
            return new(_paths.Resolve(projection.JournalPath), projection.Stamp, row.Header?.ToJson(), row.HeaderRead,
                withState ? Detail(projection)?.ReadState() : null);
        }

        internal void Header(string id, string path, SessionViewJournalHeader header, string? json,
            AgentSessionCacheFileStamp before, AgentSessionCacheFileStamp after)
            => Update(id, path, (row, detail) =>
            {
                if (row.Projection.Stamp != before) return null;
                var view = row.Projection.ViewState;
                var projection = row.Projection with
                {
                    Stamp = after,
                    SpaceId = NormalizeOptionalText(header.SpaceId) ?? row.Projection.SpaceId,
                    ViewState = view is null ? null : view with
                    {
                        ParentSessionId = view.ParentSessionId ?? NormalizeOptionalText(header.ParentSessionId),
                        CreatedByJson = view.CreatedByJson ?? SerializeCreatedBy(header.CreatedBy),
                    },
                };
                return (new(projection, SessionViewJournalHeader.FromJson(json), true), detail with { Stamp = after });
            });

        internal void State(SessionViewStateRowWrite write)
            => Update(write.SessionId, write.JournalPath, (row, detail) =>
            {
                var stamp = write.Stamp ?? TryGetStamp(write.JournalPath);
                if (stamp is null || write.ExpectedStamp is { } expected && row.Projection.Stamp != expected) return null;
                var projection = row.Projection with
                {
                    Stamp = stamp.Value,
                    SpaceId = NormalizeOptionalText(write.Header?.SpaceId) ?? row.Projection.SpaceId,
                    ViewState = ToAgentLocalState(write.State),
                };
                var header = write.HeaderJson is null ? row.Header : SessionViewJournalHeader.FromJson(write.HeaderJson);
                return (new(projection, header, row.HeaderRead || write.HeaderJson is not null),
                    detail.WithState(write.StateJson) with { Stamp = stamp.Value });
            });

        internal void Fill(string id, string path, AgentSessionCacheFileStamp stamp, SessionViewLocalState? state, string json)
            => Update(id, path, (row, detail) =>
            {
                if (row.Projection.Stamp != stamp || detail.LocalStateKnown) return null;
                return (row with { Projection = row.Projection with { ViewState = ToAgentLocalState(state ?? new SessionViewLocalState()) } },
                    detail.WithState(json));
            });

        private SessionDetailDocument? Detail(AgentSessionCacheProjection projection)
        {
            var item = _details.Get(Key(projection.Summary.SessionId));
            return item?.Value.Stamp == projection.Stamp ? item.Value : null;
        }

        private void Update(string id, string path,
            Func<SessionListDocument, SessionDetailDocument, (SessionListDocument Row, SessionDetailDocument Detail)?> update)
        {
            var key = Key(id);
            if (_rows.Get(key) is not { } item || _paths.Resolve(item.Value.Projection.JournalPath) != path) return;
            var detail = Detail(item.Value.Projection);
            if (detail is not null && update(item.Value, detail) is { } changed)
                Save(key, changed.Row, changed.Detail, item.Version);
        }

        // The list document is the concurrency guard for both documents. Losing a race is a
        // cache miss, never a reason to overwrite another client's projection or repeat an append.
        private void Save(string key, SessionListDocument row, SessionDetailDocument detail, string version)
        {
            var projection = row.Projection with { JournalPath = _paths.Store(row.Projection.JournalPath) };
            try { _rows.Store.Commit([_rows.Put(key, row with { Projection = projection }, version), _details.Put(key, detail, null)]); }
            catch (ProfileConflictException) { }
        }

        internal void Remove(string id)
        {
            if (_rows.Get(Key(id)) is { } item) Remove(item);
        }

        private bool Remove(CatalogItem<SessionListDocument> item)
        {
            try
            {
                var key = Key(item.Value.Projection.Summary.SessionId);
                _rows.Store.Commit([new(item.Path, null, item.Version), new(_details.PathOf(key), null)]);
                return true;
            }
            catch (ProfileConflictException) { return false; }
        }
    }
}
