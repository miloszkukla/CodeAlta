using System.Text.Json;
using CodeAlta.Catalog;
using CodeAlta.Core.Storage;
using CodeAlta.Plugins.Abstractions;
using Microsoft.Data.Sqlite;

namespace CodeAlta.Plugins;

// Keep records under the plugin's table prefix for removal. A read of an empty collection
// does not create the table or consume a migration version.
internal sealed class SqlitePluginRecords(IApplicationDatabase database, string owner, string tablePrefix) : IPluginRecordBackend
{
    private readonly string _table = tablePrefix + "codealta_records_v1";

    public async ValueTask<PluginRecordData?> GetAsync(string collection, string id, CancellationToken cancellationToken)
        => (await ReadAsync(collection, id, [], cancellationToken).ConfigureAwait(false)).SingleOrDefault();

    public ValueTask<IReadOnlyList<PluginRecordData>> QueryAsync(string collection, ProfileFilter[] filters, CancellationToken cancellationToken)
        => ReadAsync(collection, null, filters, cancellationToken);

    private ValueTask<IReadOnlyList<PluginRecordData>> ReadAsync(string collection, string? id, ProfileFilter[] filters, CancellationToken cancellationToken)
        => database.ReadAsync<IReadOnlyList<PluginRecordData>>(owner, async (connection, token) =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT 1 FROM sqlite_schema WHERE type = 'table' AND name = $table COLLATE NOCASE;";
            command.Parameters.AddWithValue("$table", _table);
            if (await command.ExecuteScalarAsync(token).ConfigureAwait(false) is null) return [];

            command.Parameters.Clear();
            command.CommandText = $"SELECT id, json, version FROM {_table} WHERE plugin_owner = $owner AND collection = $collection"
                + (id is null ? ";" : " AND id = $id;");
            command.Parameters.AddWithValue("$owner", owner);
            command.Parameters.AddWithValue("$collection", collection);
            if (id is not null) command.Parameters.AddWithValue("$id", id);

            var records = new List<PluginRecordData>();
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                using var json = JsonDocument.Parse(reader.GetString(1));
                if (Matches(filters, json.RootElement))
                    records.Add(new(reader.GetString(0), json.RootElement.Clone(), reader.GetString(2)));
            }

            records.Sort(static (left, right) => string.CompareOrdinal(left.Id, right.Id));
            return records;
        }, cancellationToken);

    // Keep nested fields, arrays and scalar comparisons consistent with the document API.
    private static bool Matches(ProfileFilter[] filters, JsonElement value)
    {
        foreach (var filter in filters)
            if (!filter.Matches(value)) return false;
        return true;
    }

    public async ValueTask<IReadOnlyList<string?>> CommitAsync(IReadOnlyList<PluginRecordChange> changes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (changes.Count == 0) return [];
        var versions = new string?[changes.Count];
        await database.WriteAsync(owner, async (connection, token) =>
        {
            await EnsureTableAsync(connection, token).ConfigureAwait(false);
            const string Target = "WHERE plugin_owner = $owner AND collection = $collection AND id = $id";
            await using var current = Command(connection, $"SELECT version FROM {_table} {Target};");
            await using var delete = Command(connection, $"DELETE FROM {_table} {Target};");
            await using var put = Command(connection, $"""
                INSERT INTO {_table} (plugin_owner, collection, id, json, version)
                VALUES ($owner, $collection, $id, $json, $version)
                ON CONFLICT(plugin_owner, collection, id) DO UPDATE SET json = excluded.json, version = excluded.version;
                """);
            var json = put.Parameters.Add("$json", SqliteType.Text);
            var version = put.Parameters.Add("$version", SqliteType.Text);

            // WriteAsync holds BEGIN IMMEDIATE. No other connection can change a version between
            // its check and mutation. A conflict at any position rolls the entire batch back.
            for (var index = 0; index < changes.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                var change = changes[index];
                if (change.ExpectedVersion is { } expected)
                {
                    BindKey(current, change);
                    var stored = (string?)await current.ExecuteScalarAsync(token).ConfigureAwait(false);
                    if (expected != (stored ?? "")) throw new ProfileConflictException();
                }

                var command = change.Value is null ? delete : put;
                BindKey(command, change);
                if (change.Value is { } value)
                {
                    json.Value = value.GetRawText();
                    version.Value = versions[index] = Guid.NewGuid().ToString("N");
                }
                await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
        }, cancellationToken).ConfigureAwait(false);
        return versions;
    }

    private async ValueTask EnsureTableAsync(SqliteConnection connection, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            CREATE TABLE IF NOT EXISTS {_table} (
                plugin_owner TEXT NOT NULL,
                collection TEXT NOT NULL,
                id TEXT NOT NULL,
                json TEXT NOT NULL,
                version TEXT NOT NULL,
                PRIMARY KEY (plugin_owner, collection, id)
            ) WITHOUT ROWID;
            """;
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);

        // Never share a populated table with another owner.
        command.CommandText = $"SELECT plugin_owner FROM {_table} LIMIT 1;";
        if (await command.ExecuteScalarAsync(token).ConfigureAwait(false) is string registered && registered != owner)
            throw new InvalidOperationException("Another plugin owns this records table.");
    }

    private SqliteCommand Command(SqliteConnection connection, string sql)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$owner", owner);
        command.Parameters.Add("$collection", SqliteType.Text);
        command.Parameters.Add("$id", SqliteType.Text);
        return command;
    }

    private static void BindKey(SqliteCommand command, PluginRecordChange change)
    {
        command.Parameters["$collection"].Value = change.Collection;
        command.Parameters["$id"].Value = change.Id;
    }
}
