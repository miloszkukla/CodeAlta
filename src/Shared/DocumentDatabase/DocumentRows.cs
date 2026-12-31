using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodeAlta.Core.Storage;
using Microsoft.Data.Sqlite;

namespace CodeAlta.Storage;

internal static class DocumentRows
{
    // Ordinary tables retain their SQLite rowid (including an INTEGER PRIMARY KEY alias). WITHOUT ROWID
    // tables use their declared composite key. table_info deliberately omits generated columns.
    private sealed record Table(string Name, string? RowId, string[] Columns, int[] Key)
    {
        public string Projection => (RowId is null ? "" : RowId + ",") + string.Join(",", Columns.Select(Quote));

        public string Folder => Name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') && Name.Length <= 80
            ? "t_" + Name
            : "h_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Name)));
    }

    private static List<Table> Tables(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT name, wr, type FROM pragma_table_list WHERE schema='main'
              AND (name NOT GLOB 'sqlite_*' OR name='sqlite_sequence')
            ORDER BY name='sqlite_sequence', name
            """;
        var names = new List<(string Name, bool WithoutRowId)>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                if (reader.GetString(2) == "table") names.Add((reader.GetString(0), reader.GetBoolean(1)));
            }
        }

        var tables = new List<Table>();
        command.CommandText = "SELECT name, pk FROM pragma_table_info($name) ORDER BY cid";
        var parameter = command.Parameters.Add("$name", SqliteType.Text);
        foreach (var (name, withoutRowId) in names)
        {
            parameter.Value = name;
            using var reader = command.ExecuteReader();
            var columns = new List<string>();
            var key = new List<int>();
            while (reader.Read())
            {
                if (reader.GetInt32(1) != 0) key.Add(columns.Count);
                columns.Add(reader.GetString(0));
            }

            var rowId = withoutRowId ? null : new[] { "_rowid_", "rowid", "oid" }
                .First(alias => !columns.Contains(alias, StringComparer.OrdinalIgnoreCase));
            tables.Add(new Table(name, rowId, [.. columns], [.. key]));
        }

        return tables;
    }

    internal static IEnumerable<(string Path, byte[] Content)> Select(SqliteConnection connection, string prefix)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        foreach (var table in Tables(connection))
        {
            using var query = connection.CreateCommand();
            query.CommandText = $"SELECT {table.Projection} FROM {Quote(table.Name)}";
            using var reader = query.ExecuteReader();
            var folder = Path.Combine(prefix, table.Folder);
            var offset = table.RowId is null ? 0 : 1;
            while (reader.Read())
            {
                string key;
                if (table.RowId is null)
                {
                    writer.WriteStartArray();
                    foreach (var column in table.Key) Write(writer, reader, column);
                    writer.WriteEndArray();
                    writer.Flush();
                    key = Convert.ToHexString(SHA256.HashData(buffer.WrittenSpan));
                    buffer.ResetWrittenCount();
                    writer.Reset(buffer);
                }
                else key = reader.GetInt64(0).ToString(CultureInfo.InvariantCulture);

                writer.WriteStartObject();
                writer.WriteString("Table", table.Name);
                if (table.RowId is not null) writer.WriteNumber("RowId", reader.GetInt64(0));
                writer.WriteStartObject("Columns");
                for (var index = 0; index < table.Columns.Length; index++)
                {
                    writer.WritePropertyName(table.Columns[index]);
                    Write(writer, reader, index + offset);
                }
                writer.WriteEndObject();
                writer.WriteEndObject();
                writer.Flush();
                yield return (Path.Combine(folder, key + ".json"), buffer.WrittenSpan.ToArray());
                buffer.ResetWrittenCount();
                writer.Reset(buffer);
            }
        }
    }

    internal static void Insert(SqliteConnection connection, IEnumerable<ProfileDocument> rows)
    {
        var tables = Tables(connection);
        var grouped = rows.ToLookup(row => Path.GetFileName(Path.GetDirectoryName(row.Path)), StringComparer.Ordinal);
        var inserted = 0;
        foreach (var table in tables)
        {
            using var command = connection.CreateCommand();
            if (table.Name == "sqlite_sequence")
            {
                // Inserting AUTOINCREMENT rows creates these entries itself. Restore the actual high water marks.
                command.CommandText = "DELETE FROM sqlite_sequence;";
                command.ExecuteNonQuery();
            }
            if (!grouped.Contains(table.Folder)) continue;

            var count = table.Columns.Length + (table.RowId is null ? 0 : 1);
            for (var index = 0; index < count; index++) command.Parameters.AddWithValue("$p" + index, DBNull.Value);
            command.CommandText = $"INSERT INTO {Quote(table.Name)} ({table.Projection}) VALUES ({string.Join(",", Enumerable.Range(0, count).Select(i => "$p" + i))})";
            command.Prepare();
            foreach (var document in grouped[table.Folder])
            {
                using var json = JsonDocument.Parse(document.Content);
                var row = json.RootElement;
                if (row.GetProperty("Table").GetString() != table.Name) throw new InvalidDataException("This row belongs to another table.");
                var values = row.GetProperty("Columns");
                var index = 0;
                if (table.RowId is not null) command.Parameters[index++].Value = row.GetProperty("RowId").GetInt64();
                foreach (var column in table.Columns) command.Parameters[index++].Value = Read(values.GetProperty(column));
                command.ExecuteNonQuery();
                inserted++;
            }
        }

        if (inserted != rows.Count()) throw new InvalidDataException("The store contains rows without a table.");
    }

    // FTS5 keeps its own internal index pages. Only the external content rows are documents.
    internal static void RebuildFullText(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_schema WHERE type='table' AND sql LIKE 'CREATE VIRTUAL TABLE % USING fts5(%'";
        var indexes = new List<string>();
        using (var result = command.ExecuteReader())
            while (result.Read()) indexes.Add(Quote(result.GetString(0)));
        foreach (var index in indexes)
        {
            command.CommandText = $"INSERT INTO {index}({index}) VALUES ('rebuild')";
            command.ExecuteNonQuery();
        }
    }

    private static void Write(Utf8JsonWriter writer, SqliteDataReader reader, int index)
    {
        switch (reader.GetValue(index))
        {
            case DBNull: writer.WriteNullValue(); break;
            case long integer: writer.WriteNumberValue(integer); break;
            case string text:
                // SQLite permits malformed UTF-8 in TEXT via a cast. The driver silently replaces it.
                // Reject lossy commits while allowing a legitimate Unicode replacement character.
                if (text.Contains('\uFFFD') && !Encoding.UTF8.GetBytes(text).AsSpan().SequenceEqual(reader.GetFieldValue<byte[]>(index)))
                    throw new NotSupportedException("Document storage requires UTF-8 text. Store arbitrary bytes as a BLOB.");
                writer.WriteStringValue(text);
                break;
            case double real:
                // JSON alone cannot distinguish the floating-point value 1.0 from the integer 1.
                writer.WriteStartObject();
                writer.WriteString("Real", real.ToString("R", CultureInfo.InvariantCulture));
                writer.WriteEndObject();
                break;
            case byte[] blob:
                writer.WriteStartObject();
                writer.WriteBase64String("Binary", blob);
                writer.WriteEndObject();
                break;
            default: throw new InvalidDataException("Unsupported SQL value.");
        }
    }

    private static object Read(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null => DBNull.Value,
        JsonValueKind.Number => value.GetInt64(),
        JsonValueKind.String => value.GetString()!,
        JsonValueKind.Object when value.TryGetProperty("Binary", out var binary) => binary.GetBytesFromBase64(),
        JsonValueKind.Object => double.Parse(value.GetProperty("Real").GetString()!, CultureInfo.InvariantCulture),
        _ => throw new InvalidDataException("Unsupported row value."),
    };

    private static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
}
