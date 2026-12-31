using CodeAlta.Agent;
using CodeAlta.Catalog;
using CodeAlta.Plugin.Statistics.History;
using CodeAlta.Plugin.Statistics.Query;

namespace CodeAlta.Plugin.Statistics.Store;

/// <summary>Persistence for the Statistics engine and its commands. The host owns the store's lifetime.</summary>
internal interface IStatisticsStore
{
    const string FolderBackfillKey = "folders.backfill_after";
    const string CompleteFromKey = "history.complete_from_day";

    LocalDays Days { get; }
    ValueTask InitializeAsync(bool restoreArchives, CancellationToken cancellationToken);
    StatisticsQueries CreateQueries(IProjectDirectory? directory, TimeProvider? time = null);
    ValueTask<int> CountSessionsAsync(CancellationToken cancellationToken);
    ValueTask<IReadOnlyDictionary<string, string>> GetAllMetaAsync(CancellationToken cancellationToken = default);
    ValueTask SetMetaAsync(IReadOnlyDictionary<string, string?> values, CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyDictionary<string, string>> GetProjectNamesAsync(CancellationToken cancellationToken = default);
    ValueTask SetProjectNamesAsync(IReadOnlyDictionary<string, string> names, CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<string>> ListSessionsWithoutFolderAsync(string after, int limit, CancellationToken cancellationToken = default);
    ValueTask SetFolderKeysAsync(IReadOnlyList<(string SessionId, string FolderKey)> keys, string? after, CancellationToken cancellationToken = default);

    // Updating a session commits its facts, roll-ups and journal cursor together.
    ValueTask<(IReadOnlyDictionary<string, JournalRow> Rows, long? Revision)> ReadCursorsAsync(CancellationToken cancellationToken);
    ValueTask<(JournalRow? Row, long? Revision)> ReadCursorAsync(string sessionId, CancellationToken cancellationToken, bool restart = false);
    ValueTask<JournalRow?> GetJournalAsync(string sessionId, CancellationToken cancellationToken = default);
    ValueTask<ApplyResult> ApplyAsync(ApplyRequest request, CancellationToken cancellationToken = default);
    ValueTask MarkDeletedAsync(IReadOnlyCollection<string> sessionIds, long? revision, CancellationToken cancellationToken);
    ValueTask<(int Sessions, IReadOnlyList<int> ChangedDays)> ForgetDeletedAsync(CancellationToken cancellationToken = default);
    ValueTask ResetAsync(CancellationToken cancellationToken = default);

    // The durable archive outlives projection resets and plugin deactivation.
    bool HasArchive { get; }
    int SavedSessions { get; }
    ValueTask<StatisticsArchiveEntry> SaveArchiveAsync(string sessionId, SessionStatisticsSource? source, CancellationToken token);
    ValueTask<bool> VerifyArchiveAsync(SessionStatisticsRetirementReceipt receipt, CancellationToken token);
    ValueTask<bool> ReconcileDeletedArchiveAsync(SessionStatisticsRetirementReceipt receipt, bool artifactsRemaining, CancellationToken token);
    ValueTask RestoreArchivesAsync(CancellationToken token, IReadOnlySet<string>? present = null, string? sessionId = null);
    ValueTask<bool> HasArchivedGenerationAsync(string sessionId, CancellationToken token);

    ValueTask<IReadOnlyDictionary<string, string>> ListRevisionsAsync(CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<StatisticsFactRow>> ReadPublishedRowsAsync(string sessionId, long fromQuarter, CancellationToken cancellationToken = default);
}
