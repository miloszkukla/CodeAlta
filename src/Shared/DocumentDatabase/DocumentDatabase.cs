using System.Text.Json;
using System.Text.Json.Serialization;
using CodeAlta.Core.Storage;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace CodeAlta.Storage;

// The plugin contract accepts arbitrary SQL and migrations. Give each callback an isolated query engine.
// Its only durable state is a schema document and one JSON document per row. A writer must replace the
// schema revision in the same transaction as the affected rows, including on a delete-only transaction.
internal sealed class DocumentDatabase(IProfileDocuments store, string path, string? metadataPath = null, bool reuseQueries = false)
{
    private readonly string _metadata = metadataPath ?? Path.Combine(path, "schema.json");
    private readonly string _rows = Path.Combine(path, "rows") + Path.DirectorySeparatorChar;
    private Snapshot? _cached;
    private readonly Lock _gate = new();
    private SqliteConnection? _queries;
    private string? _queryVersion;

    internal static DocumentDatabase? For(string path, string? metadataPath = null, bool reuseQueries = false)
        => ProfileDocuments.For(path) is { } documents ? new(documents, path, metadataPath, reuseQueries) : null;

    internal bool Exists => store.Stat(_metadata) is not null;

    // Always check the provider. Only reuse a set of documents while its authoritative revision is current.
    // Recheck after a paged read because another host may have committed between pages.
    private Snapshot Load()
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var cached = Volatile.Read(ref _cached);
            if (cached is not null && cached.Version == store.Stat(_metadata)?.Version) return cached;
            var head = store.Get(_metadata);
            var rows = store.List(_rows);
            if (store.Stat(_metadata)?.Version != head?.Version) continue;
            var schema = head is null ? null : JsonSerializer.Deserialize(head.Content, DatabaseJson.Default.DatabaseSchema);
            if (head is not null && schema is not { Format: 1 } || (schema?.Count ?? 0) != rows.Count)
                throw new InvalidDataException("Missing or unsupported database schema or incomplete rows.");
            var snapshot = new Snapshot(head?.Version, schema, rows.ToDictionary(row => row.Path, StringComparer.Ordinal));
            Volatile.Write(ref _cached, snapshot);
            return snapshot;
        }

        throw new IOException("The database changed repeatedly while reading its rows.");
    }

    internal Operation Open(bool readOnly = false)
    {
        var snapshot = Load();
        // Keep a read-only in-memory projection for the current revision of long-lived stores. Readers
        // borrow separate connections. An existing reader can finish when the next revision retires it.
        if (readOnly && reuseQueries)
        {
            lock (_gate)
            {
                if (_queries is null || _queryVersion != snapshot.Version)
                {
                    var projection = Project(snapshot, $"Data Source={Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False");
                    _queries?.Dispose();
                    _queries = projection;
                    _queryVersion = snapshot.Version;
                }

                return new Operation(this, Connect(_queries.ConnectionString, readOnly: true), snapshot);
            }
        }

        return new Operation(this, Project(snapshot, "Data Source=:memory:;Pooling=False", readOnly), snapshot);
    }

    internal void CloseQueries()
    {
        lock (_gate)
        {
            _queries?.Dispose();
            _queries = null;
        }
    }

    private static SqliteConnection Connect(string connectionString, bool readOnly)
    {
        var connection = new SqliteConnection(connectionString);
        try
        {
            connection.Open();
            // The schema comes from the store. Disallow opening other databases, including VACUUM INTO.
            raw.sqlite3_limit(connection.Handle, raw.SQLITE_LIMIT_ATTACHED, 0);
            Execute(connection, "PRAGMA temp_store=MEMORY; PRAGMA trusted_schema=OFF;"
                + (readOnly ? " PRAGMA foreign_keys=ON; PRAGMA query_only=ON;" : " PRAGMA foreign_keys=OFF;"));
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static SqliteConnection Project(Snapshot snapshot, string connectionString, bool readOnly = false)
    {
        var connection = Connect(connectionString, readOnly: false);
        try
        {
            if (snapshot.Schema is { } schema)
            {
                Execute(connection, $"PRAGMA user_version={schema.UserVersion}; PRAGMA application_id={schema.ApplicationId};");
                foreach (var table in schema.Tables) CreateObject(connection, table, table: true);
                // Install triggers after the inserts: replaying a row must not replay its side effects.
                DocumentRows.Insert(connection, snapshot.Rows.Values);
                if (schema.Tables.Any(IsVirtualTable)) DocumentRows.RebuildFullText(connection);
                foreach (var statement in schema.Objects) CreateObject(connection, statement, table: false);
            }

            Execute(connection, readOnly ? "PRAGMA foreign_keys=ON; PRAGMA query_only=ON;" : "PRAGMA foreign_keys=ON;");
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    internal sealed record Snapshot(string? Version, DatabaseSchema? Schema, Dictionary<string, ProfileDocument> Rows);

    // The caller owns Connection. Disposing without Commit abandons even a locally completed SQL transaction.
    internal sealed class Operation(DocumentDatabase database, SqliteConnection connection, Snapshot snapshot)
    {
        internal SqliteConnection Connection => connection;
        internal bool IsNew => snapshot.Schema is null;
        internal void Commit() => snapshot = database.Commit(snapshot, connection);
    }

    private Snapshot Commit(Snapshot snapshot, SqliteConnection connection)
    {
        var rows = new Dictionary<string, ProfileDocument>(StringComparer.Ordinal);
        var changes = new List<ProfileChange>();
        foreach (var (key, content) in DocumentRows.Select(connection, _rows))
        {
            snapshot.Rows.TryGetValue(key, out var old);
            if (old is not null && old.Content.AsSpan().SequenceEqual(content))
            {
                rows.Add(key, old);
                continue;
            }

            changes.Add(new ProfileChange(key, content, old?.Version ?? "", Json: true));
            rows.Add(key, new ProfileDocument(key, content, "", default));
        }

        foreach (var (key, removed) in snapshot.Rows)
            if (!rows.ContainsKey(key)) changes.Add(new ProfileChange(key, null, removed.Version));

        var tables = new List<string>();
        var objects = new List<string>();
        using var query = connection.CreateCommand();
        query.CommandText = """
            SELECT type, sql FROM sqlite_schema WHERE sql IS NOT NULL AND name NOT GLOB 'sqlite_*'
              AND name NOT IN (SELECT name FROM pragma_table_list WHERE schema='main' AND type='shadow')
            -- A view must exist before its INSTEAD OF triggers. Keep trigger creation order.
            ORDER BY type = 'trigger', rowid
            """;
        using (var result = query.ExecuteReader())
        {
            while (result.Read())
            {
                var statement = result.GetString(1);
                if (IsVirtualTable(statement) && !IsDerivedIndex(statement))
                    throw new NotSupportedException("Document storage supports external-content FTS5 indexes and their vocabulary.");
                (result.GetString(0) == "table" ? tables : objects).Add(statement);
            }
        }

        query.CommandText = "PRAGMA user_version;";
        var userVersion = (long)query.ExecuteScalar()!;
        query.CommandText = "PRAGMA application_id;";
        var applicationId = (long)query.ExecuteScalar()!;
        if (changes.Count == 0 && snapshot.Schema is { } current
            && current.UserVersion == userVersion && current.ApplicationId == applicationId
            && current.Tables.SequenceEqual(tables) && current.Objects.SequenceEqual(objects)) return snapshot;

        var schema = new DatabaseSchema(1, Guid.NewGuid(), rows.Count, userVersion, applicationId, [.. tables], [.. objects]);
        changes.Insert(0, new ProfileChange(_metadata, JsonSerializer.SerializeToUtf8Bytes(schema, DatabaseJson.Default.DatabaseSchema),
            snapshot.Version ?? "", Json: true));
        IReadOnlyList<string?> versions;
        try
        {
            versions = store.Commit(changes);
        }
        catch (ProfileConflictException)
        {
            // A row edited independently can conflict while the schema version stays unchanged.
            // Discard both projections so that retrying reads the edit and its new version.
            Volatile.Write(ref _cached, null);
            CloseQueries();
            throw;
        }
        for (var index = 1; index < changes.Count; index++)
        {
            if (changes[index].Content is null) continue;
            var key = changes[index].Path;
            rows[key] = rows[key] with { Version = versions[index]! };
        }
        var next = new Snapshot(versions[0], schema, rows);
        Volatile.Write(ref _cached, next);
        return next;
    }

    // Explicit backups and the server's pre-upgrade rollback copies use the same document transaction.
    internal void CopyTo(string destination, bool overwrite = false, Action<SqliteConnection>? edit = null)
    {
        var copy = new DocumentDatabase(store, destination);
        var previous = copy.Load();
        if (!overwrite && previous.Schema is not null) throw new IOException("The backup already exists.");
        var operation = Open();
        using var source = operation.Connection;
        if (operation.IsNew) throw new FileNotFoundException("The source database does not exist.", path);
        edit?.Invoke(source);
        copy.Commit(previous, source);
    }

    internal void RestoreFrom(string source) => new DocumentDatabase(store, source).CopyTo(path, overwrite: true);

    internal IEnumerable<string> Copies(string directory)
    {
        var prefix = Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar;
        return store.ListMetadata(prefix)
            .Where(item => Path.GetFileName(item.Path) == "schema.json"
                && Path.GetDirectoryName(Path.GetDirectoryName(item.Path)) == directory)
            .OrderByDescending(item => item.LastWriteTimeUtc)
            .Select(item => Path.GetDirectoryName(item.Path)!);
    }

    internal void DeleteCopy(string backup)
    {
        var copy = new DocumentDatabase(store, backup);
        var state = copy.Load();
        if (state.Version is null) return;
        var changes = new List<ProfileChange> { new(copy._metadata, null, state.Version) };
        changes.AddRange(state.Rows.Values.Select(row => new ProfileChange(row.Path, null, row.Version)));
        store.Commit(changes);
    }

    private static bool IsVirtualTable(string sql) => sql.StartsWith("CREATE VIRTUAL TABLE ", StringComparison.OrdinalIgnoreCase);

    private static bool IsDerivedIndex(string sql) => IsVirtualTable(sql)
        && (sql.Contains(" USING fts5vocab(", StringComparison.OrdinalIgnoreCase)
            || sql.Contains(" USING fts5(", StringComparison.OrdinalIgnoreCase)
                && sql.Contains("content='", StringComparison.OrdinalIgnoreCase)
                && !sql.Contains("content=''", StringComparison.OrdinalIgnoreCase));

    // sqlite_schema records a single normalized CREATE statement per object. Ask SQLite for the tail
    // instead of splitting at semicolons, which are also valid inside a trigger or quoted identifier.
    private static void CreateObject(SqliteConnection connection, string sql, bool table)
    {
        var allowed = table
            ? sql.StartsWith("CREATE TABLE ", StringComparison.OrdinalIgnoreCase) || IsDerivedIndex(sql)
            : sql.StartsWith("CREATE INDEX ", StringComparison.OrdinalIgnoreCase)
                || sql.StartsWith("CREATE UNIQUE INDEX ", StringComparison.OrdinalIgnoreCase)
                || sql.StartsWith("CREATE VIEW ", StringComparison.OrdinalIgnoreCase)
                || sql.StartsWith("CREATE TRIGGER ", StringComparison.OrdinalIgnoreCase);
        if (!allowed || sql.Contains('\0')) throw new InvalidDataException("Invalid document database schema.");
        var result = raw.sqlite3_prepare_v2(connection.Handle, sql, out var statement, out var tail);
        using (statement)
        {
            if (result != raw.SQLITE_OK || !string.IsNullOrWhiteSpace(tail) || raw.sqlite3_step(statement) != raw.SQLITE_DONE)
                throw new InvalidDataException("Cannot create the document database schema.");
        }
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}

internal sealed record DatabaseSchema(int Format, Guid Revision, int Count, long UserVersion, long ApplicationId, string[] Tables, string[] Objects);

[JsonSerializable(typeof(DatabaseSchema))]
internal sealed partial class DatabaseJson : JsonSerializerContext;
