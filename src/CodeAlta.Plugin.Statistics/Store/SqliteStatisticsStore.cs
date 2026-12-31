using System.Text;
using CodeAlta.Agent;
using CodeAlta.Catalog;
using CodeAlta.Plugin.Statistics.Facts;
using Microsoft.Data.Sqlite;

namespace CodeAlta.Plugin.Statistics.Store;

internal sealed class SqliteStatisticsStore(IApplicationDatabase database, LocalDays days,
    StatisticsArchiveStore? archives, CancellationToken lifetime) : StatisticsStore(days, archives, lifetime)
{
    private int _generation = -1;

    internal override async ValueTask<T> ReadAsync<T>(Func<SqlSession, T> read, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(read);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(Lifetime, cancellationToken);
        var token = linked.Token;
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (NeedsMigration) await PrepareAsync(token).ConfigureAwait(false);
            try
            {
                return await database.ReadAsync(Owner, (connection, _) =>
                {
                    using var session = new SqlSession(connection);
                    return ValueTask.FromResult(read(session));
                }, token).ConfigureAwait(false);
            }
            catch (SqliteException) when (attempt == 0 && NeedsMigration)
            {
                // Recovery replaced the file after the generation check. Reopen its schema once.
            }
        }
    }

    internal override async ValueTask WriteAsync(Action<SqlSession> write, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(write);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(Lifetime, cancellationToken);
        var token = linked.Token;
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (NeedsMigration) await PrepareAsync(token).ConfigureAwait(false);
            try
            {
                await database.WriteAsync(Owner, (connection, _) =>
                {
                    using var session = new SqlSession(connection);
                    write(session);
                    return ValueTask.CompletedTask;
                }, token).ConfigureAwait(false);
                return;
            }
            catch (SqliteException) when (attempt == 0 && NeedsMigration)
            {
                // The failed transaction was rolled back on a replacement file.
            }
        }
    }

    private bool NeedsMigration => Volatile.Read(ref _generation) != database.Generation;

    protected override async ValueTask PrepareAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(Lifetime, cancellationToken);
        linked.Token.ThrowIfCancellationRequested();
        var generation = database.Generation;
        await database.MigrateAsync(Owner, Prefix, SchemaVersion, (connection, from, to, token) =>
        {
            if (from < 1)
            {
                using var sql = new SqlSession(connection);
                sql.ExecuteScript(SchemaV1());
            }

            if (from < 2)
            {
                // The time between the start and the end of a run that is not time of the run (see RunRow.SkippedMs).
                using var sql = new SqlSession(connection);
                sql.Execute($"ALTER TABLE {Table("run")} ADD COLUMN skipped_ms INTEGER NOT NULL DEFAULT 0");
            }

            if (from < 3)
            {
                using var sql = new SqlSession(connection);
                sql.Execute($"CREATE TABLE {Table("archive")} (session_id TEXT PRIMARY KEY, generation TEXT NOT NULL, facts_version INTEGER NOT NULL, full_source INTEGER NOT NULL, recorded_metrics TEXT NOT NULL, effective INTEGER NOT NULL, source_seen INTEGER NOT NULL)");
            }

            if (from < 4)
            {
                // The space a session records: a chat is counted in its own space. Sessions read before have none,
                // and are counted in the default space, as the window lists them.
                using var sql = new SqlSession(connection);
                if (sql.ScalarLong($"SELECT COUNT(*) FROM pragma_table_info('{Table("session")}') WHERE name = 'space_id'") == 0)
                    sql.Execute($"ALTER TABLE {Table("session")} ADD COLUMN space_id TEXT");
            }

            if (from < 5)
            {
                // The key of the folder of a session (SessionFolders): a session whose project the catalog does not have counts
                // under the project of its folder. The sessions read before get it from the header of their journal, once, in the
                // background (StatisticsEngine.BackfillFolderKeysAsync): their facts are not read again.
                using var sql = new SqlSession(connection);
                if (sql.ScalarLong($"SELECT COUNT(*) FROM pragma_table_info('{Table("session")}') WHERE name = 'folder_key'") == 0)
                    sql.Execute($"ALTER TABLE {Table("session")} ADD COLUMN folder_key TEXT");
                sql.Execute($"CREATE INDEX IF NOT EXISTS {Table("session")}_by_folder ON {Table("session")} (folder_key)");
                if (from >= 1)
                    SetMeta(sql, new Dictionary<string, string?> { [FolderBackfillKey] = string.Empty });
            }

            if (from < 6)
            {
                // The runs of scripts of Code Mode: their family of facts, a row per run, the calls scripts make, the exec calls of a
                // turn and the run of the script that started a session. A store created at this version has the tables of its facts
                // already (SchemaV1 creates every family); the sessions are read again for version 9 of the facts.
                using var sql = new SqlSession(connection);
                bool HasTable(string name) => sql.ScalarLong("SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = @p0", Table(name)) != 0;
                bool HasColumn(string table, string column) => sql.ScalarLong($"SELECT COUNT(*) FROM pragma_table_info('{Table(table)}') WHERE name = @p0", column) != 0;
                foreach (var level in new[] { RollupLevel.Quarter, RollupLevel.Day, RollupLevel.Month, RollupLevel.Year })
                {
                    if (!HasTable(FactTables.Scripts.Name + level.Suffix()))
                        sql.ExecuteScript(FactTables.Scripts.CreateSql(Prefix, level));
                    if (!HasColumn(FactTables.Tools.Name + level.Suffix(), "script_calls"))
                        sql.Execute($"ALTER TABLE {FactTables.Tools.TableName(Prefix, level)} ADD COLUMN script_calls INTEGER NOT NULL DEFAULT 0");
                }

                if (!HasColumn("run", "exec_calls"))
                    sql.Execute($"ALTER TABLE {Table("run")} ADD COLUMN exec_calls INTEGER NOT NULL DEFAULT 0");
                if (!HasColumn("session", "script_run_id"))
                    sql.Execute($"ALTER TABLE {Table("session")} ADD COLUMN script_run_id TEXT");
                sql.Execute($"CREATE INDEX IF NOT EXISTS {Table("session")}_by_script_run ON {Table("session")} (script_run_id)");
                sql.ExecuteScript($"CREATE TABLE IF NOT EXISTS {Table("script_run")} (session_id TEXT NOT NULL, run_id TEXT NOT NULL, script TEXT NOT NULL, origin TEXT NOT NULL, title TEXT, status TEXT NOT NULL, error TEXT, "
                    + "start_ms INTEGER NOT NULL, end_ms INTEGER, duration_ms INTEGER, resumes_run_id TEXT, provider TEXT NOT NULL, model TEXT NOT NULL, calls INTEGER NOT NULL, steps INTEGER NOT NULL, "
                    + "steps_failed INTEGER NOT NULL, sessions INTEGER NOT NULL, wait_ms INTEGER NOT NULL, PRIMARY KEY (session_id, run_id)) WITHOUT ROWID;"
                    + $"CREATE INDEX IF NOT EXISTS {Table("script_run")}_by_start ON {Table("script_run")} (start_ms);");
            }

            if (from < 7)
            {
                // The row counts of a saved session, kept with its mark: a start checks that its rows are all there without reading its
                // saved copy. A mark written before has none, and gets them at the next start that finds its rows.
                using var sql = new SqlSession(connection);
                if (sql.ScalarLong($"SELECT COUNT(*) FROM pragma_table_info('{Table("archive")}') WHERE name = 'row_counts'") == 0)
                    sql.Execute($"ALTER TABLE {Table("archive")} ADD COLUMN row_counts TEXT");
            }

            if (from < 8)
            {
                using var sql = new SqlSession(connection);
                // Earlier journals have no request timing. Keep their turn output, but never
                // use it as the numerator of a rate without its matching generation interval.
                var run = Table("run");
                bool HasRunColumn(string column) => sql.ScalarLong($"SELECT COUNT(*) FROM pragma_table_xinfo('{run}') WHERE name = '{column}'") > 0;
                if (!HasRunColumn("generation_ticks"))
                    sql.Execute($"ALTER TABLE {run} ADD COLUMN generation_ticks INTEGER");
                if (!HasRunColumn("estimated_output_tokens"))
                    sql.Execute($"ALTER TABLE {run} ADD COLUMN estimated_output_tokens INTEGER");
                if (!HasRunColumn("reported_generation_tokens"))
                    sql.Execute($"ALTER TABLE {run} ADD COLUMN reported_generation_tokens INTEGER");
                if (!HasRunColumn("ttft_ticks"))
                    sql.Execute($"ALTER TABLE {run} ADD COLUMN ttft_ticks INTEGER");
                if (!HasRunColumn("tokens_per_second"))
                    sql.Execute($"ALTER TABLE {run} ADD COLUMN tokens_per_second REAL GENERATED ALWAYS AS "
                        + $"(CASE WHEN generation_ticks >= {AgentGenerationSample.MinimumRateTicks} THEN COALESCE(reported_generation_tokens, estimated_output_tokens) * {TimeSpan.TicksPerSecond}.0 / generation_ticks END) VIRTUAL");
            }

            return ValueTask.CompletedTask;
        }, linked.Token).ConfigureAwait(false);
        Volatile.Write(ref _generation, generation);
    }

    private string SchemaV1()
    {
        var builder = new StringBuilder();
        builder.Append($"CREATE TABLE {Table("meta")} (key TEXT NOT NULL PRIMARY KEY, value TEXT NOT NULL) WITHOUT ROWID;");
        builder.Append($"CREATE TABLE {Table("journal")} (session_id TEXT NOT NULL PRIMARY KEY, read_offset INTEGER NOT NULL, file_length INTEGER NOT NULL, file_stamp INTEGER NOT NULL, first_line_length INTEGER, first_line_hash INTEGER, state BLOB NOT NULL, facts_version INTEGER NOT NULL, floor_q INTEGER NOT NULL, updated_ms INTEGER NOT NULL, open_runs INTEGER NOT NULL DEFAULT 0, deleted INTEGER NOT NULL DEFAULT 0) WITHOUT ROWID;");
        builder.Append($"CREATE TABLE {Table("session")} (session_id TEXT NOT NULL PRIMARY KEY, project_ref TEXT, session_kind TEXT, parent_session_id TEXT, created_by_kind TEXT, created_by_session_id TEXT, automation_id TEXT, title TEXT, provider TEXT, permission_mode TEXT, first_ms INTEGER, last_ms INTEGER, deleted INTEGER NOT NULL DEFAULT 0) WITHOUT ROWID;");
        builder.Append($"CREATE INDEX {Table("session")}_by_last ON {Table("session")} (last_ms);");
        builder.Append($"CREATE INDEX {Table("session")}_by_project ON {Table("session")} (project_ref);");
        builder.Append($"CREATE TABLE {Table("project")} (project_ref TEXT NOT NULL PRIMARY KEY, name TEXT NOT NULL, updated_ms INTEGER NOT NULL) WITHOUT ROWID;");
        builder.Append($"CREATE TABLE {Table("run")} (session_id TEXT NOT NULL, run_id TEXT NOT NULL, start_ms INTEGER NOT NULL, end_ms INTEGER NOT NULL, outcome INTEGER NOT NULL, sender INTEGER NOT NULL, prompt_kind INTEGER NOT NULL, prompt_chars INTEGER NOT NULL, prompt_words INTEGER NOT NULL, requests INTEGER NOT NULL, tool_calls INTEGER NOT NULL, tool_failures INTEGER NOT NULL, input_tokens INTEGER NOT NULL, output_tokens INTEGER NOT NULL, compactions INTEGER NOT NULL, answer_chars INTEGER NOT NULL, answer_words INTEGER NOT NULL, cost_usd_micro INTEGER NOT NULL, cost_credits_micro INTEGER NOT NULL, provider TEXT NOT NULL, model TEXT NOT NULL, effort TEXT NOT NULL, permission_mode TEXT NOT NULL, PRIMARY KEY (session_id, run_id)) WITHOUT ROWID;");
        builder.Append($"CREATE INDEX {Table("run")}_by_start ON {Table("run")} (start_ms);");
        foreach (var table in FactTables.All)
        {
            foreach (var level in new[] { RollupLevel.Quarter, RollupLevel.Day, RollupLevel.Month, RollupLevel.Year })
            {
                builder.Append(table.CreateSql(Prefix, level));
            }
        }

        builder.Append($"CREATE TABLE {Table("extreme_q")} (session_id TEXT NOT NULL, q INTEGER NOT NULL, measure INTEGER NOT NULL, subject TEXT NOT NULL, value INTEGER NOT NULL, run_id TEXT, at_ms INTEGER NOT NULL, PRIMARY KEY (session_id, q, measure, subject)) WITHOUT ROWID;");
        builder.Append($"CREATE INDEX {Table("extreme_q")}_by_q ON {Table("extreme_q")} (q);");
        foreach (var level in new[] { RollupLevel.Day, RollupLevel.Month, RollupLevel.Year })
        {
            builder.Append($"CREATE TABLE {Table("extreme" + level.Suffix())} (p INTEGER NOT NULL, measure INTEGER NOT NULL, subject TEXT NOT NULL, value INTEGER NOT NULL, session_id TEXT NOT NULL, run_id TEXT, at_ms INTEGER NOT NULL, PRIMARY KEY (p, measure, subject)) WITHOUT ROWID;");
        }

        return builder.ToString();
    }
}
