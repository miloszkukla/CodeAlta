using System.Globalization;
using CodeAlta.Agent.Runtime;
using CodeAlta.Core.Storage;

namespace CodeAlta.Catalog;

// Every change to turns or usage is committed with its session's index header. The header's
// concurrency token guards the whole set, including replacing or removing a session.
internal sealed class SessionJournalDocumentIndex(IApplicationDatabase database)
{
    private readonly JournalDocumentPaths _paths = new(database);
    private readonly CatalogDocuments<AgentSessionJournalIndexRow> _rows =
        new(database, "session-index", CatalogDocumentJsonContext.Default.AgentSessionJournalIndexRow);

    private CatalogDocuments<AgentSessionJournalIndexTurn> Turns(string sessionId)
        => new(database, "session-turns", CatalogDocumentJsonContext.Default.AgentSessionJournalIndexTurn, sessionId);

    private CatalogDocuments<AgentSessionJournalIndexUsage> Usage(string sessionId)
        => new(database, "session-usage", CatalogDocumentJsonContext.Default.AgentSessionJournalIndexUsage, sessionId);

    private AgentSessionJournalIndexRow Resolve(AgentSessionJournalIndexRow row)
        => row with { JournalPath = _paths.Resolve(row.JournalPath) };

    internal Task<AgentSessionJournalIndexRow?> ReadRowAsync(string sessionId, CancellationToken token)
        => CatalogDocuments.TryAsync(() => _rows.Get(sessionId) is { } item ? Resolve(item.Value) : null, token);

    internal Task<AgentSessionJournalIndexTurns?> ReadTurnsAsync(string sessionId, CancellationToken token)
        => ReadSnapshotAsync(sessionId, row => new AgentSessionJournalIndexTurns(row,
            [.. Turns(sessionId).Read().Select(item => item.Value).OrderBy(turn => turn.Turn.Number)]), token);

    internal Task<AgentSessionJournalIndexUsages?> ReadUsageAsync(string sessionId, CancellationToken token)
        => ReadSnapshotAsync(sessionId, row => new AgentSessionJournalIndexUsages(row,
            [.. Usage(sessionId).Read().Select(item => item.Value).OrderBy(record => record.Offset)]), token);

    internal async Task<IReadOnlyList<AgentSessionJournalIndexTurn>> ReadRunsAsync(string sessionId, IReadOnlyCollection<string> runIds,
        CancellationToken token)
        => await ReadSnapshotAsync(sessionId, _ =>
        {
            var turns = Turns(sessionId);
            var results = new List<AgentSessionJournalIndexTurn>();
            foreach (var runId in runIds)
            {
                token.ThrowIfCancellationRequested();
                results.AddRange(turns.Read(new ProfileFilter("Turn.RunId", runId)).Select(item => item.Value)
                    .Where(turn => turn.Turn.RunId == runId).OrderBy(turn => turn.Turn.Number));
            }
            return results;
        }, token).ConfigureAwait(false) ?? [];

    // A read spanning requests can straddle a concurrent commit. Retry from the new header once,
    // then report a cache miss so the caller can project the authoritative journal.
    private Task<T?> ReadSnapshotAsync<T>(string sessionId, Func<AgentSessionJournalIndexRow, T> read, CancellationToken token)
        where T : class
        => CatalogDocuments.TryAsync(() =>
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                token.ThrowIfCancellationRequested();
                if (_rows.Get(sessionId) is not { } row) return null;
                var result = read(Resolve(row.Value));
                if (_rows.Store.Stat(row.Path)?.Version == row.Version) return result;
            }
            return null;
        }, token);

    internal Task<bool> WriteAsync(AgentSessionJournalIndexUpdate update, CancellationToken token)
        => CatalogDocuments.TryAsync(() =>
        {
            var id = update.Row.SessionId;
            var old = _rows.Get(id);
            if (update.Expected is { } expected && (old is null || old.Value.Length != expected.Length
                || old.Value.LastWriteUtcTicks != expected.LastWriteTimeUtc.Ticks)) return false;

            var changes = new Dictionary<string, ProfileChange>(StringComparer.Ordinal);
            var turns = Turns(id);
            var usage = Usage(id);
            if (update.Replace && old is not null)
            {
                ScheduleDeletes(turns.Prefix, changes);
                ScheduleDeletes(usage.Prefix, changes);
            }
            foreach (var turn in update.Turns)
            {
                var change = turns.Put(turn.Turn.Number.ToString(CultureInfo.InvariantCulture), turn, null);
                changes[change.Path] = change;
            }
            foreach (var record in update.Usage)
            {
                var change = usage.Put(record.Offset.ToString(CultureInfo.InvariantCulture), record, null);
                changes[change.Path] = change;
            }
            token.ThrowIfCancellationRequested();
            var row = update.Row with { JournalPath = _paths.Store(update.Row.JournalPath) };
            _rows.Store.Commit([_rows.Put(id, row, old?.Version ?? ""), .. changes.Values]);
            return true;
        }, token);

    internal Task RemoveAsync(string id, CancellationToken token)
        => CatalogDocuments.TryAsync(() =>
        {
            if (_rows.Delete(id) is not { } row) return false;
            var changes = new Dictionary<string, ProfileChange>(StringComparer.Ordinal);
            ScheduleDeletes(Turns(id).Prefix, changes);
            ScheduleDeletes(Usage(id).Prefix, changes);
            token.ThrowIfCancellationRequested();
            _rows.Store.Commit([row, .. changes.Values]);
            return true;
        }, token);

    private void ScheduleDeletes(string prefix, Dictionary<string, ProfileChange> changes)
    {
        foreach (var existing in _rows.Store.ListMetadata(prefix))
            changes[existing.Path] = new(existing.Path, null, existing.Version);
    }
}
