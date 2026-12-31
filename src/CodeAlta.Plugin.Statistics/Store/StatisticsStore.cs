using System.Globalization;
using CodeAlta.Agent;
using CodeAlta.Catalog;
using CodeAlta.Core.Storage;
using CodeAlta.Plugin.Statistics.Facts;
using CodeAlta.Plugin.Statistics.Journal;
using CodeAlta.Plugin.Statistics.Query;
using CodeAlta.Plugins.Abstractions;
using Microsoft.Data.Sqlite;

namespace CodeAlta.Plugin.Statistics.Store;

/// <summary>
/// Stores Statistics facts, sessions, runs and journal cursors. Each session update commits as one transaction.
/// Document reports aggregate quarter-hour facts on demand. SQLite also maintains roll-ups for days, months and years.
/// </summary>
/// <remarks>
/// <para>
/// SQLite maintains roll-ups in the same transaction as the facts: the rows a catch-up adds are added to its quarter hours, its local
/// days, its months and its years. When a session is replaced (a rewritten file, a new version of the facts) the roll-ups of the days
/// it touched are added up again from the quarter hours of every session, because a largest value cannot be taken away. When the
/// version of the roll-ups or the time zone changes, every roll-up is added up again from the facts alone.
/// </para>
/// <para>No row holds text of a session but its title, in the form <see cref="SessionTitles.Clean"/> gives it, and the name of its project.</para>
/// </remarks>
internal abstract partial class StatisticsStore : IStatisticsStore
{
    /// <summary>The version of the tables, kept by the host for the plugin.</summary>
    public const int SchemaVersion = 8;

    /// <summary>The version of the roll-ups: when it changes, they are added up again from the facts.</summary>
    public const int RollupVersion = 1;

    /// <summary>The key of the version of the roll-ups in the <c>meta</c> table.</summary>
    public const string RollupVersionKey = "rollup.version";

    /// <summary>The key of the time zone of the roll-ups in the <c>meta</c> table.</summary>
    public const string RollupTimeZoneKey = "rollup.timezone";

    /// <summary>
    /// The key, in the <c>meta</c> table, of the sessions that still wait for the key of their folder from their header: the last
    /// session that got it, in the order of their identifiers (empty to start). Absent when none waits, as in a store created with
    /// the column.
    /// </summary>
    public const string FolderBackfillKey = IStatisticsStore.FolderBackfillKey;

    internal const string DataUpdatedKey = "data.updated_ms";
    internal const string CompleteFromKey = IStatisticsStore.CompleteFromKey;
    internal const string Owner = "plugin:statistics";
    internal const string TablePrefix = "statistics_";

    protected StatisticsStore(LocalDays days, StatisticsArchiveStore? archives, CancellationToken lifetime)
    {
        ArgumentNullException.ThrowIfNull(days);
        Days = days;
        _archives = archives;
        Lifetime = lifetime;
    }

    // Only host registrations for the built-in Statistics plugin install this callback.
    internal static void Attach(PluginBase instance, IApplicationDatabase database, CancellationToken lifetime)
    {
        var statistics = (StatisticsPlugin)instance;
        statistics.AttachStore(Create(database, new LocalDays(TimeZoneInfo.Local), statistics.Archives, lifetime));
    }

    internal static StatisticsStore Create(IApplicationDatabase database, LocalDays days,
        StatisticsArchiveStore? archives = null, CancellationToken lifetime = default)
        => database.Documents is { } documents
            ? new DocumentStatisticsStore(documents, Path.Combine(database.DatabasePath, "plugins", TablePrefix), days, archives, lifetime)
            : new SqliteStatisticsStore(database, days, archives, lifetime);

    protected CancellationToken Lifetime { get; }
    public string Prefix => TablePrefix;
    public StatisticsQueries CreateQueries(IProjectDirectory? directory, TimeProvider? time = null)
        => new(this, directory, time);

    public ValueTask<int> CountSessionsAsync(CancellationToken cancellationToken)
        => ReadAsync(sql => sql.Documents?.CountSessions() ?? (int)sql.ScalarLong($"SELECT COUNT(*) FROM {Table("journal")}"), cancellationToken);

    /// <summary>Gets the local days of the time zone of the roll-ups.</summary>
    public LocalDays Days { get; }

    /// <summary>Gets the name of a table of the store.</summary>
    /// <param name="name">The name without the prefix.</param>
    /// <returns>The name with the prefix.</returns>
    public string Table(string name) => Prefix + name;

    /// <summary>Creates the tables and adds the roll-ups up again when their version or the time zone changed.</summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task representing the operation.</returns>
    public ValueTask InitializeAsync(CancellationToken cancellationToken = default) => InitializeAsync(restoreArchives: true, cancellationToken);

    // The engine restores the saved sessions itself once it knows which journals are present: a second pass here would only
    // read the archive again.
    public async ValueTask InitializeAsync(bool restoreArchives, CancellationToken cancellationToken)
    {
        await PrepareAsync(cancellationToken).ConfigureAwait(false);

        var version = await GetMetaAsync(RollupVersionKey, cancellationToken).ConfigureAwait(false);
        var zone = await GetMetaAsync(RollupTimeZoneKey, cancellationToken).ConfigureAwait(false);
        if (version != RollupVersion.ToString(CultureInfo.InvariantCulture) || zone != Days.TimeZone.Id)
        {
            await RebuildRollupsAsync(cancellationToken).ConfigureAwait(false);
        }

        if (restoreArchives)
        {
            await RestoreArchivesAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    protected virtual ValueTask PrepareAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
    protected virtual ValueTask<long?> ReadRevisionAsync(CancellationToken cancellationToken) => ValueTask.FromResult<long?>(null);

    /// <summary>Gets a value of the <c>meta</c> table.</summary>
    /// <param name="key">The key.</param>
    /// <param name="cancellationToken">A token to cancel the read.</param>
    /// <returns>The value; null when there is none.</returns>
    public ValueTask<string?> GetMetaAsync(string key, CancellationToken cancellationToken = default)
        => ReadAsync(sql => sql.Documents is { } docs
                ? docs.Get("meta", key)?.Text("value")
                : sql.Scalar($"SELECT value FROM {Table("meta")} WHERE key = @p0", key) as string, cancellationToken);

    /// <summary>Gets every value of the <c>meta</c> table.</summary>
    /// <param name="cancellationToken">A token to cancel the read.</param>
    /// <returns>The values by key.</returns>
    public ValueTask<IReadOnlyDictionary<string, string>> GetAllMetaAsync(CancellationToken cancellationToken = default)
        => ReadAsync<IReadOnlyDictionary<string, string>>(
            sql => sql.Documents is { } docs
                ? docs.Rows("meta").ToDictionary(r => r.Text("key"), r => r.Text("value"), StringComparer.Ordinal)
                : sql.Query($"SELECT key, value FROM {Table("meta")}", static reader => (reader.GetString(0), reader.GetString(1))).ToDictionary(static pair => pair.Item1, static pair => pair.Item2, StringComparer.Ordinal),
            cancellationToken);

    /// <summary>Sets values of the <c>meta</c> table; a null value removes the key.</summary>
    /// <param name="values">The values by key.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A task representing the write.</returns>
    public ValueTask SetMetaAsync(IReadOnlyDictionary<string, string?> values, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        return WriteAsync(sql => SetMeta(sql, values), cancellationToken);
    }

    /// <summary>Lists the sessions that have no key of their folder, after a session in the order of their identifiers.</summary>
    /// <param name="after">The last session listed before; empty for the first.</param>
    /// <param name="limit">The most sessions listed.</param>
    /// <param name="cancellationToken">A token to cancel the read.</param>
    /// <returns>The sessions, in the order of their identifiers.</returns>
    public ValueTask<IReadOnlyList<string>> ListSessionsWithoutFolderAsync(string after, int limit, CancellationToken cancellationToken = default)
        => ReadAsync<IReadOnlyList<string>>(
            sql => sql.Documents is { } docs
                ? docs.Rows("session").Where(r => r["folder_key"] is null)
                .Select(r => r.Text("session_id")).Where(id => string.CompareOrdinal(id, after) > 0).Order(StringComparer.Ordinal).Take(limit).ToArray()
                : sql.Query($"SELECT session_id FROM {Table("session")} WHERE folder_key IS NULL AND session_id > @p0 ORDER BY session_id LIMIT @p1", static reader => reader.GetString(0), after, (long)limit),
            cancellationToken);

    /// <summary>Gives sessions the keys of their folders, where they have none yet, and saves how far the backfill went, in one transaction.</summary>
    /// <param name="keys">The sessions and the keys of their folders.</param>
    /// <param name="after">The last session the backfill looked at; null when it is over.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A task representing the write.</returns>
    public ValueTask SetFolderKeysAsync(IReadOnlyList<(string SessionId, string FolderKey)> keys, string? after, CancellationToken cancellationToken = default)
        => WriteAsync(
            sql =>
            {
                foreach (var (sessionId, folderKey) in keys)
                {
                    if (sql.Documents is { } docs)
                    {
                        if (docs.Get("session", sessionId) is { } row && row["folder_key"] is null)
                        {
                            row["folder_key"] = folderKey;
                            docs.Put("session", row);
                        }
                        continue;
                    }
                    sql.Execute($"UPDATE {Table("session")} SET folder_key = @p1 WHERE session_id = @p0 AND folder_key IS NULL", sessionId, folderKey);
                }

                SetMeta(sql, new Dictionary<string, string?> { [FolderBackfillKey] = after });
            },
            cancellationToken);

    /// <summary>Reads the last committed data update in the caller's snapshot; older databases retain their journal catch-up time.</summary>
    internal DateTimeOffset? ReadDataUpdatedAt(SqlSession sql)
    {
        var milliseconds = sql.Documents is { } docs
            ? long.TryParse(docs.Get("meta", DataUpdatedKey)?.Text("value"), CultureInfo.InvariantCulture, out var updated)
                ? updated : docs.Rows("journal").Select(r => r.Number("updated_ms")).DefaultIfEmpty().Max()
            : sql.ScalarLong($"SELECT COALESCE((SELECT CAST(value AS INTEGER) FROM {Table("meta")} WHERE key=@p0), (SELECT MAX(updated_ms) FROM {Table("journal")}))", DataUpdatedKey);
        return milliseconds > 0 && milliseconds <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()
            ? DateTimeOffset.FromUnixTimeMilliseconds(milliseconds) : null;
    }

    // Called inside the same write transaction as the data, never on a query, status publication or page open.
    private void RecordDataUpdate(SqlSession sql)
        => SetMeta(sql, new Dictionary<string, string?>
        {
            [DataUpdatedKey] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
        });

    // An implementation detail shared with the report builder. Neither callback is on IStatisticsStore.
    internal abstract ValueTask<T> ReadAsync<T>(Func<SqlSession, T> read, CancellationToken cancellationToken = default);
    internal abstract ValueTask WriteAsync(Action<SqlSession> write, CancellationToken cancellationToken = default);

    /// <summary>Gets where the reading of every journal stopped.</summary>
    /// <param name="cancellationToken">A token to cancel the read.</param>
    /// <returns>The rows by session.</returns>
    public async ValueTask<IReadOnlyDictionary<string, JournalRow>> ListJournalsAsync(CancellationToken cancellationToken = default)
        => (await ReadCursorsAsync(cancellationToken).ConfigureAwait(false)).Rows;

    public ValueTask<(IReadOnlyDictionary<string, JournalRow> Rows, long? Revision)> ReadCursorsAsync(CancellationToken cancellationToken)
        => ReadAsync<(IReadOnlyDictionary<string, JournalRow>, long?)>(
            sql => sql.Documents is { } docs
                ? (docs.Rows("journal").Select(ReadJournal).ToDictionary(row => row.SessionId, StringComparer.OrdinalIgnoreCase), docs.Revision)
                : (sql.Query(SelectJournal(), ReadJournal).ToDictionary(static row => row.SessionId, StringComparer.OrdinalIgnoreCase), null),
            cancellationToken);

    /// <summary>Gets where the reading of a journal stopped.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="cancellationToken">A token to cancel the read.</param>
    /// <returns>The row; null when the journal was never read.</returns>
    public async ValueTask<JournalRow?> GetJournalAsync(string sessionId, CancellationToken cancellationToken = default)
        => (await ReadCursorAsync(sessionId, cancellationToken).ConfigureAwait(false)).Row;

    private async ValueTask<(JournalRow?, long?)> RestartCursorAsync(CancellationToken cancellationToken)
        => (null, await ReadRevisionAsync(cancellationToken).ConfigureAwait(false));

    public ValueTask<(JournalRow? Row, long? Revision)> ReadCursorAsync(string sessionId, CancellationToken cancellationToken, bool restart = false)
    {
        if (restart) return RestartCursorAsync(cancellationToken);
        return ReadAsync<(JournalRow?, long?)>(sql => sql.Documents is { } docs
                ? (docs.Get("journal", sessionId) is { } row ? ReadJournal(row) : null, docs.Revision)
                : (sql.Query(SelectJournal() + " WHERE session_id = @p0", ReadJournal, sessionId).FirstOrDefault(), null), cancellationToken);
    }

    /// <summary>Marks the sessions whose journal is gone: their facts stay.</summary>
    /// <param name="sessionIds">The sessions.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A task representing the write.</returns>
    public ValueTask MarkDeletedAsync(IReadOnlyCollection<string> sessionIds, CancellationToken cancellationToken = default)
        => MarkDeletedAsync(sessionIds, null, cancellationToken);

    public ValueTask MarkDeletedAsync(IReadOnlyCollection<string> sessionIds, long? revision, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sessionIds);
        return sessionIds.Count == 0
            ? ValueTask.CompletedTask
            : WriteAsync(
                sql =>
                {
                    var changed = 0;
                    foreach (var id in sessionIds)
                    {
                        if (sql.Documents is { } docs)
                        {
                            if (revision is { } started) docs.FromCursor(id, started);
                            foreach (var table in new[] { "journal", "session" })
                            {
                                if (docs.Get(table, id) is not { } row || row.Number("deleted") != 0) continue;
                                row["deleted"] = 1;
                                docs.Put(table, row);
                                if (table == "journal") changed++;
                            }
                            continue;
                        }
                        changed += sql.Execute($"UPDATE {Table("journal")} SET deleted = 1 WHERE session_id = @p0 AND deleted = 0", id);
                        sql.Execute($"UPDATE {Table("session")} SET deleted = 1 WHERE session_id = @p0", id);
                    }

                    if (changed > 0) RecordDataUpdate(sql);
                },
                cancellationToken);
    }

    /// <summary>
    /// Gets the names of the projects the sessions were created for, as they were last resolved.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the read.</param>
    /// <returns>The names by project reference.</returns>
    public ValueTask<IReadOnlyDictionary<string, string>> GetProjectNamesAsync(CancellationToken cancellationToken = default)
        => ReadAsync<IReadOnlyDictionary<string, string>>(
            sql => sql.Documents is { } docs
                ? docs.Rows("project").ToDictionary(r => r.Text("project_ref"), r => r.Text("name"), StringComparer.OrdinalIgnoreCase)
                : sql.Query($"SELECT project_ref, name FROM {Table("project")}", static reader => (reader.GetString(0), reader.GetString(1)))
                .ToDictionary(static pair => pair.Item1, static pair => pair.Item2, StringComparer.OrdinalIgnoreCase),
            cancellationToken);

    /// <summary>Remembers the names of projects.</summary>
    /// <param name="names">The names by project reference.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A task representing the write.</returns>
    public ValueTask SetProjectNamesAsync(IReadOnlyDictionary<string, string> names, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(names);
        return names.Count == 0
            ? ValueTask.CompletedTask
            : WriteAsync(
                sql =>
                {
                    var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    foreach (var (reference, name) in names)
                    {
                        if (sql.Documents is { } docs)
                        {
                            docs.Put("project", new StatisticsRow { ["project_ref"] = reference, ["name"] = name, ["updated_ms"] = now });
                            continue;
                        }
                        sql.Execute($"INSERT INTO {Table("project")} (project_ref, name, updated_ms) VALUES (@p0, @p1, @p2) ON CONFLICT (project_ref) DO UPDATE SET name = excluded.name, updated_ms = excluded.updated_ms", reference, name, now);
                    }
                },
                cancellationToken);
    }

    /// <summary>Saves one catch-up of a session: its facts, the roll-ups and the cursor, in one transaction.</summary>
    /// <param name="request">What to save.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>What changed.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is null.</exception>
    public async ValueTask<ApplyResult> ApplyAsync(ApplyRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ApplyResult? result = null;
        StatisticsDocuments? documents = null;
        await WriteAsync(sql =>
        {
            documents = sql.Documents;
            if (request.CursorRevision is { } revision) documents?.FromCursor(request.SessionId, revision);
            result = Apply(sql, request);
        }, cancellationToken).ConfigureAwait(false);
        return documents is null ? result! : result! with { CommittedRevision = documents.Revision };
    }

    /// <summary>Removes the facts of the sessions whose journal is gone.</summary>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>The number of sessions forgotten and the days whose numbers changed.</returns>
    public async ValueTask<(int Sessions, IReadOnlyList<int> ChangedDays)> ForgetDeletedAsync(CancellationToken cancellationToken = default)
    {
        var sessions = 0;
        IReadOnlyList<int> days = [];
        await WriteAsync(
            sql =>
            {
                var ids = sql.Documents is { } docs
                    ? docs.Rows("journal", new ProfileFilter("deleted", 1L)).Select(r => r.Text("session_id")).Where(id => docs.Get("archive", id) is null).ToList()
                    : sql.Query($"SELECT session_id FROM {Table("journal")} WHERE deleted = 1 AND session_id NOT IN (SELECT session_id FROM {Table("archive")})", static reader => reader.GetString(0));
                var quarters = new HashSet<int>();
                foreach (var id in ids)
                {
                    RemoveSession(sql, id, quarters);
                    if (sql.Documents is { } records)
                    {
                        records.Delete("session", id);
                        records.Delete("journal", id);
                        continue;
                    }
                    sql.Execute($"DELETE FROM {Table("session")} WHERE session_id = @p0", id);
                    sql.Execute($"DELETE FROM {Table("journal")} WHERE session_id = @p0", id);
                }

                sessions = ids.Count;
                days = RecomputeRollups(sql, quarters);
                if (sessions > 0) RecordDataUpdate(sql);
            },
            cancellationToken).ConfigureAwait(false);
        return (sessions, days);
    }

    /// <summary>
    /// Empties every table of the plugin: the facts, the roll-ups, the sessions, where each journal was read to, and the choice of the user.
    /// The tables stay, at their version.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A task representing the write.</returns>
    public async ValueTask ResetAsync(CancellationToken cancellationToken = default)
    {
        // Include archive preparation in the reset's snapshot. Each archive saved here commits
        // exactly one protection mark. Any other revision change belongs to another writer.
        var revision = await ReadRevisionAsync(cancellationToken).ConfigureAwait(false);
        // Validate the irreplaceable archive BEFORE clearing anything: every saved copy is read and checked (Payload).
        // Migration is idempotent and never issues deletion receipts.
        foreach (var archive in await ReadArchivesAsync(cancellationToken).ConfigureAwait(false)) _ = archive.Payload;
        var saved = await PreserveDeletedAsync(cancellationToken).ConfigureAwait(false);
        var archives = await ReadArchivesAsync(cancellationToken).ConfigureAwait(false);
        foreach (var archive in archives) _ = archive.Payload;
        await WriteAsync(
            sql =>
            {
                // The prefix is the name of the plugin followed by an underscore, which LIKE reads as any character: compare the start of the name.
                if (sql.Documents is { } docs)
                {
                    if (docs.Revision != revision + saved) throw new ProfileConflictException();
                    docs.Clear();
                }
                else
                {
                    var tables = sql.Query(
                        "SELECT name FROM sqlite_master WHERE type = 'table' AND substr(name, 1, length(@p0)) = @p0",
                        static reader => reader.GetString(0),
                        Prefix);
                    foreach (var table in tables)
                    {
                        sql.Execute($"DELETE FROM {table}");
                    }
                }

                foreach (var archive in archives)
                {
                    ImportArchive(sql, archive.Entry, archive.Payload);
                }

                SetMeta(sql, new Dictionary<string, string?> { [RollupVersionKey] = RollupVersion.ToString(CultureInfo.InvariantCulture), [RollupTimeZoneKey] = Days.TimeZone.Id });
                RecordDataUpdate(sql);
            },
            cancellationToken).ConfigureAwait(false);
        SavedSessions = archives.Count;
    }

    private ApplyResult Apply(SqlSession sql, ApplyRequest request)
    {
        var batch = request.Batch;
        var session = request.SessionId;
        var floor = request.FloorQuarter;
        var oldQuarters = new HashSet<int>();
        if (request.Replace)
        {
            RemoveSession(sql, session, oldQuarters);
        }

        var newQuarters = new HashSet<int>();
        var rows = 0;
        foreach (var table in FactTables.All)
        {
            var factRows = table.Extract(batch).Where(row => row.Quarter >= floor).ToList();
            if (sql.Documents is { } records)
            {
                records.AddFacts(table, session, factRows);
                newQuarters.UnionWith(factRows.Select(row => row.Quarter));
                rows += factRows.Count;
                continue;
            }

            var upsert = table.UpsertSql(Prefix, RollupLevel.Quarter);
            foreach (var row in factRows)
            {
                sql.Execute(upsert, [session, (long)row.Quarter, .. row.Keys, .. Boxed(row.Measures)]);
                newQuarters.Add(row.Quarter);
                rows++;
            }

            if (!request.Replace)
            {
                AddToRollups(sql, table, factRows);
            }
        }

        var extremes = ExtremeRows(batch, floor);
        foreach (var extreme in extremes)
        {
            if (sql.Documents is { } records)
            {
                var previous = records.Get("extreme_q", session, extreme.Quarter, (long)extreme.Measure, extreme.Subject);
                if (previous is null || extreme.Value > previous.Number("value")
                    || (extreme.Value == previous.Number("value") && extreme.AtMs < previous.Number("at_ms")))
                {
                    records.Put("extreme_q", StatisticsRow.From(["session_id", "q", "measure", "subject", "value", "run_id", "at_ms"],
                        session, extreme.Quarter, (long)extreme.Measure, extreme.Subject, extreme.Value, extreme.RunId, extreme.AtMs));
                }
            }
            else sql.Execute(ExtremeUpsertSql(RollupLevel.Quarter), session, (long)extreme.Quarter, (long)extreme.Measure, extreme.Subject, extreme.Value, extreme.RunId, extreme.AtMs);
            newQuarters.Add(extreme.Quarter);
            rows++;
        }

        if (!request.Replace && sql.Documents is null)
        {
            AddExtremesToRollups(sql, extremes);
        }

        IReadOnlyList<int> changed;
        if (request.Replace)
        {
            oldQuarters.UnionWith(newQuarters);
            changed = RecomputeRollups(sql, oldQuarters);
        }
        else
        {
            changed = [.. newQuarters.Select(Days.DayOf).Distinct().Order()];
        }

        WriteRuns(sql, session, batch, floor);
        WriteScriptRuns(sql, session, batch, floor);
        WriteSession(sql, batch);
        WriteJournal(sql, request);
        RecordDataUpdate(sql);
        if (sql.Documents is { } documents)
        {
            if (documents.Get("archive", session) is { } archive)
            {
                archive["effective"] = 0;
                archive["source_seen"] = request.VerifiedArchiveReplacement ? 1 : 0;
                documents.Put("archive", archive);
            }
        }
        else sql.Execute($"UPDATE {Table("archive")} SET effective=0,source_seen=@p1 WHERE session_id=@p0", session, request.VerifiedArchiveReplacement ? 1L : 0L);
        if (request.Meta is { Count: > 0 } meta)
        {
            SetMeta(sql, meta.ToDictionary(static pair => pair.Key, static pair => (string?)pair.Value, StringComparer.Ordinal));
        }

        return new ApplyResult(changed, rows);
    }

    private void RemoveSession(SqlSession sql, string session, HashSet<int> quarters)
    {
        if (sql.Documents is { } docs)
        {
            docs.RemoveSession(session, quarters);
            return;
        }
        foreach (var table in FactTables.All)
        {
            var name = table.TableName(Prefix, RollupLevel.Quarter);
            foreach (var quarter in sql.Query($"SELECT DISTINCT q FROM {name} WHERE session_id = @p0", static reader => (int)reader.GetInt64(0), session))
            {
                quarters.Add(quarter);
            }

            sql.Execute($"DELETE FROM {name} WHERE session_id = @p0", session);
        }

        var extreme = Table("extreme_q");
        foreach (var quarter in sql.Query($"SELECT DISTINCT q FROM {extreme} WHERE session_id = @p0", static reader => (int)reader.GetInt64(0), session))
        {
            quarters.Add(quarter);
        }

        sql.Execute($"DELETE FROM {extreme} WHERE session_id = @p0", session);
        sql.Execute($"DELETE FROM {Table("run")} WHERE session_id = @p0", session);
        sql.Execute($"DELETE FROM {Table("script_run")} WHERE session_id = @p0", session);
    }

    private void WriteRuns(SqlSession sql, string session, FactBatch batch, int floor)
    {
        if (batch.Runs.Count == 0)
        {
            return;
        }

        var insert = $"INSERT OR REPLACE INTO {Table("run")} (session_id, run_id, start_ms, end_ms, outcome, sender, prompt_kind, prompt_chars, prompt_words, requests, tool_calls, tool_failures, input_tokens, output_tokens, compactions, answer_chars, answer_words, cost_usd_micro, cost_credits_micro, provider, model, effort, permission_mode, skipped_ms, exec_calls, generation_ticks, estimated_output_tokens, reported_generation_tokens, ttft_ticks) "
            + "VALUES (@p0, @p1, @p2, @p3, @p4, @p5, @p6, @p7, @p8, @p9, @p10, @p11, @p12, @p13, @p14, @p15, @p16, @p17, @p18, @p19, @p20, @p21, @p22, @p23, @p24, @p25, @p26, @p27, @p28)";
        foreach (var run in batch.Runs.Values)
        {
            if (floor != int.MinValue && QuarterHour.Of(run.Start).Index < floor)
            {
                continue;
            }

            WriteRecord(sql, "run",
                insert,
                session,
                run.RunId,
                run.Start.ToUnixTimeMilliseconds(),
                run.End.ToUnixTimeMilliseconds(),
                (long)run.Outcome,
                (long)run.Sender,
                (long)run.PromptKind,
                run.PromptChars,
                run.PromptWords,
                run.Requests,
                run.ToolCalls,
                run.ToolFailures,
                run.InputTokens,
                run.OutputTokens,
                run.Compactions,
                run.AnswerChars,
                run.AnswerWords,
                Micro(run.CostUsd),
                Micro(run.CostCredits),
                run.Provider,
                run.Model,
                run.Effort,
                run.PermissionMode,
                run.SkippedMs,
                run.ExecCalls,
                run.Generation?.Sample.DurationTicks,
                run.Generation?.Sample.EstimateTokens(),
                run.Generation?.ReportedTokens,
                run.Generation?.Sample.FirstTokenLatencyTicks);
        }
    }

    private void WriteScriptRuns(SqlSession sql, string session, FactBatch batch, int floor)
    {
        if (batch.ScriptRuns.Count == 0)
        {
            return;
        }

        var insert = $"INSERT OR REPLACE INTO {Table("script_run")} (session_id, run_id, script, origin, title, status, error, start_ms, end_ms, duration_ms, resumes_run_id, provider, model, calls, steps, steps_failed, sessions, wait_ms) "
            + "VALUES (@p0, @p1, @p2, @p3, @p4, @p5, @p6, @p7, @p8, @p9, @p10, @p11, @p12, @p13, @p14, @p15, @p16, @p17)";
        foreach (var run in batch.ScriptRuns.Values)
        {
            if (floor != int.MinValue && QuarterHour.Of(run.Start).Index < floor)
            {
                continue;
            }

            WriteRecord(sql, "script_run",
                insert,
                session,
                run.RunId,
                run.Script,
                run.Origin,
                run.Title,
                run.Status,
                run.Error,
                run.Start.ToUnixTimeMilliseconds(),
                run.End?.ToUnixTimeMilliseconds(),
                run.DurationMs,
                run.ResumesRunId,
                run.Provider,
                run.Model,
                run.Calls,
                run.Steps,
                run.StepsFailed,
                run.Sessions,
                run.WaitMs);
        }
    }

    private void WriteSession(SqlSession sql, FactBatch batch)
    {
        if (batch.Session is not { } row)
        {
            return;
        }

        WriteRecord(sql, "session",
            $"INSERT INTO {Table("session")} (session_id, project_ref, session_kind, parent_session_id, created_by_kind, created_by_session_id, automation_id, title, provider, permission_mode, first_ms, last_ms, deleted, space_id, folder_key, script_run_id) "
            + "VALUES (@p0, @p1, @p2, @p3, @p4, @p5, @p6, @p7, @p8, @p9, @p10, @p11, 0, @p12, @p13, @p14) "
            + "ON CONFLICT (session_id) DO UPDATE SET project_ref = excluded.project_ref, session_kind = excluded.session_kind, parent_session_id = excluded.parent_session_id, created_by_kind = excluded.created_by_kind, "
            + "created_by_session_id = excluded.created_by_session_id, automation_id = excluded.automation_id, title = excluded.title, provider = excluded.provider, permission_mode = excluded.permission_mode, "
            + "first_ms = excluded.first_ms, last_ms = excluded.last_ms, deleted = 0, space_id = excluded.space_id, folder_key = COALESCE(excluded.folder_key, folder_key), script_run_id = excluded.script_run_id",
            row.SessionId,
            row.ProjectRef,
            row.SessionKind,
            row.ParentSessionId,
            row.CreatedByKind,
            row.CreatedBySessionId,
            row.AutomationId,
            row.Title,
            row.Provider,
            row.PermissionMode,
            row.FirstRecord?.ToUnixTimeMilliseconds(),
            row.LastRecord?.ToUnixTimeMilliseconds(),
            row.SpaceId,
            row.FolderKey,
            row.ScriptRunId);
    }

    private void WriteJournal(SqlSession sql, ApplyRequest request, long? updatedMilliseconds = null)
    {
        var cursor = request.Cursor;
        WriteRecord(sql, "journal",
            $"INSERT OR REPLACE INTO {Table("journal")} (session_id, read_offset, file_length, file_stamp, first_line_length, first_line_hash, state, facts_version, floor_q, updated_ms, open_runs, deleted) "
            + "VALUES (@p0, @p1, @p2, @p3, @p4, @p5, @p6, @p7, @p8, @p9, @p10, 0)",
            request.SessionId,
            cursor.Offset,
            request.FileLength,
            request.FileStampTicks,
            cursor.FirstLine?.Length,
            cursor.FirstLine is { } mark ? unchecked((long)mark.Hash) : null,
            cursor.State.ToUtf8Json(),
            (long)request.FactsVersion,
            (long)request.FloorQuarter,
            updatedMilliseconds ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            (long)cursor.State.OpenRuns.Count);
    }

    private static void WriteRecord(SqlSession sql, string table, string statement, params object?[] values)
    {
        if (sql.Documents is not { } docs)
        {
            sql.Execute(statement, values);
            return;
        }

        string[] columns = table switch
        {
            "run" => ["session_id", "run_id", "start_ms", "end_ms", "outcome", "sender", "prompt_kind", "prompt_chars", "prompt_words", "requests", "tool_calls", "tool_failures", "input_tokens", "output_tokens", "compactions", "answer_chars", "answer_words", "cost_usd_micro", "cost_credits_micro", "provider", "model", "effort", "permission_mode", "skipped_ms", "exec_calls", "generation_ticks", "estimated_output_tokens", "reported_generation_tokens", "ttft_ticks"],
            "script_run" => ["session_id", "run_id", "script", "origin", "title", "status", "error", "start_ms", "end_ms", "duration_ms", "resumes_run_id", "provider", "model", "calls", "steps", "steps_failed", "sessions", "wait_ms"],
            "session" => ["session_id", "project_ref", "session_kind", "parent_session_id", "created_by_kind", "created_by_session_id", "automation_id", "title", "provider", "permission_mode", "first_ms", "last_ms", "space_id", "folder_key", "script_run_id"],
            "journal" => ["session_id", "read_offset", "file_length", "file_stamp", "first_line_length", "first_line_hash", "state", "facts_version", "floor_q", "updated_ms", "open_runs"],
            _ => throw new ArgumentOutOfRangeException(nameof(table)),
        };
        var row = StatisticsRow.From(columns, values);
        if (table is "session" or "journal") row["deleted"] = 0;
        if (table == "session" && row["folder_key"] is null)
            row["folder_key"] = docs.Get(table, row["session_id"])?["folder_key"];
        docs.Put(table, row);
    }

    private static JournalRow ReadJournal(StatisticsRow row)
        => new(row.Text("session_id"), row.Number("read_offset"), row.Number("file_length"), row.Number("file_stamp"),
            row["first_line_length"] is long length ? new JournalFingerprint(length, unchecked((ulong)row.Number("first_line_hash"))) : null,
            (byte[])row["state"]!, (int)row.Number("facts_version"), (int)row.Number("floor_q"), row.Number("deleted") != 0, (int)row.Number("open_runs"));

    private string SelectJournal()
        => $"SELECT session_id, read_offset, file_length, file_stamp, first_line_length, first_line_hash, state, facts_version, floor_q, deleted, open_runs FROM {Table("journal")}";

    private static JournalRow ReadJournal(SqliteDataReader reader)
        => new(
            reader.GetString(0),
            reader.GetInt64(1),
            reader.GetInt64(2),
            reader.GetInt64(3),
            reader.IsDBNull(4) ? null : new JournalFingerprint(reader.GetInt64(4), unchecked((ulong)reader.GetInt64(5))),
            (byte[])reader.GetValue(6),
            (int)reader.GetInt64(7),
            (int)reader.GetInt64(8),
            reader.GetInt64(9) != 0,
            (int)reader.GetInt64(10));

    protected void SetMeta(SqlSession sql, IReadOnlyDictionary<string, string?> values)
    {
        foreach (var (key, value) in values)
        {
            if (sql.Documents is { } docs)
            {
                if (value is null) docs.Delete("meta", key);
                else docs.Put("meta", new StatisticsRow { ["key"] = key, ["value"] = value });
                continue;
            }
            if (value is null)
            {
                sql.Execute($"DELETE FROM {Table("meta")} WHERE key = @p0", key);
            }
            else
            {
                sql.Execute($"INSERT INTO {Table("meta")} (key, value) VALUES (@p0, @p1) ON CONFLICT (key) DO UPDATE SET value = excluded.value", key, value);
            }
        }
    }

    private static long Micro(double value) => (long)Math.Round(value * 1_000_000d, MidpointRounding.AwayFromZero);

    private static object?[] Boxed(long[] values)
    {
        var boxed = new object?[values.Length];
        for (var index = 0; index < values.Length; index++)
        {
            boxed[index] = values[index];
        }

        return boxed;
    }
}
