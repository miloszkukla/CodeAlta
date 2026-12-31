using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Core.Storage;

namespace CodeAlta.Plugin.Statistics.Store;

// The statistics plugin's fact families have different dimensions and measures. Each fact is a
// structured JSON object whose keys and measures are ordinary, independently queryable fields.
internal sealed class StatisticsRow
{
    private readonly Dictionary<string, object?> _values = new(StringComparer.Ordinal);

    internal object? this[string name]
    {
        get => _values.GetValueOrDefault(name);
        set => _values[name] = value is null or string or byte[] or long ? value : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    internal string Text(string name) => this[name] as string ?? "";
    internal long Number(string name) => this[name] as long? ?? 0;
    internal double Real(string name)
    {
        if (name != "tokens_per_second") return Number(name);
        var ticks = Number("generation_ticks");
        return ticks < AgentGenerationSample.MinimumRateTicks ? 0
            : (this["reported_generation_tokens"] as long? ?? Number("estimated_output_tokens")) * (double)TimeSpan.TicksPerSecond / ticks;
    }

    internal static StatisticsRow From(string[] fields, params object?[] values)
    {
        if (fields.Length != values.Length) throw new ArgumentException("Incorrect statistics field count.", nameof(values));
        var row = new StatisticsRow();
        for (var i = 0; i < fields.Length; i++) row[fields[i]] = values[i];
        return row;
    }

    internal static StatisticsRow Decode(byte[] content)
    {
        using var json = JsonDocument.Parse(content);
        var row = new StatisticsRow();
        foreach (var field in json.RootElement.EnumerateObject())
        {
            row[field.Name] = field.Value.ValueKind switch
            {
                JsonValueKind.Null => null,
                JsonValueKind.String when field.Name == "state" => field.Value.GetBytesFromBase64(),
                JsonValueKind.String => field.Value.GetString(),
                JsonValueKind.Number => field.Value.GetInt64(),
                _ => throw new InvalidDataException("Invalid statistics document field."),
            };
        }
        return row;
    }

    internal byte[] Encode()
    {
        using var bytes = new MemoryStream();
        using (var json = new Utf8JsonWriter(bytes))
        {
            json.WriteStartObject();
            foreach (var (name, value) in _values)
            {
                switch (value)
                {
                    case string text: json.WriteString(name, text); break;
                    case long number: json.WriteNumber(name, number); break;
                    case byte[] data: json.WriteBase64String(name, data); break;
                    case null: json.WriteNull(name); break;
                    default: throw new InvalidDataException("Unsupported statistics field.");
                }
            }
            json.WriteEndObject();
        }
        return bytes.ToArray();
    }
}

// One transaction per report or catch-up. Reports validate the whole revision. A catch-up can
// publish over changes to other sessions, but never over a reset or another change to its session.
internal sealed class StatisticsDocuments
{
    private readonly IProfileDocuments _store;
    private readonly string _root;
    private readonly string _revision;
    private readonly RevisionHead _head;
    private readonly CancellationToken _token;
    private readonly Dictionary<string, ProfileDocument?> _loaded = new(StringComparer.Ordinal);
    private readonly Dictionary<string, StatisticsRow?> _pending = new(StringComparer.Ordinal);
    private string? _session;
    private bool _global;
    private bool _cleared;
    private long _started;

    // Older stores used just an opaque revision. Treat it as the starting point of the sequence.
    private readonly record struct RevisionHead(string Version, long Sequence, long Global)
    {
        internal static RevisionHead Read(ProfileDocument? document)
        {
            if (document is null) return new("", 0, 0);
            var row = StatisticsRow.Decode(document.Content);
            return new(document.Version, row.Number("Sequence"), row.Number("Global"));
        }
    }

    internal StatisticsDocuments(IProfileDocuments store, string root, CancellationToken token)
    {
        _token = token;
        _store = store;
        _root = root;
        _revision = Path.Combine(_root, "revision", "current");
        _head = RevisionHead.Read(_store.Get(_revision));
        _started = Revision = _head.Sequence;
    }

    internal bool Current => (_store.Stat(_revision)?.Version ?? "") == _head.Version;
    internal long Revision { get; private set; }

    // The engine reads the journal outside the transaction. Include that interval in its check.
    internal void FromCursor(string session, long revision)
    {
        if (revision > _head.Sequence || revision < _head.Global) throw new ProfileConflictException();
        _started = revision;
        Observe("journal", session);
    }

    private void Observe(string table, object? session)
    {
        if (table is "meta" or "project" || session is not string id || id.Length == 0 || (_session is not null && _session != id))
            _global = true;
        else _session = id;
    }

    private string Prefix(string table) => Path.Combine(_root, table) + Path.DirectorySeparatorChar;

    private string PathOf(string table, object?[] key)
    {
        // A length-delimited key avoids collisions between dimensions that include punctuation.
        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer, System.Text.Encoding.UTF8, leaveOpen: true))
            foreach (var part in key) writer.Write(Convert.ToString(part, CultureInfo.InvariantCulture) ?? "");
        return Prefix(table) + Convert.ToHexStringLower(SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)));
    }

    private static object?[] Key(string table, StatisticsRow row) => table switch
    {
        "meta" => [row["key"]],
        "project" => [row["project_ref"]],
        "journal" or "session" or "archive" => [row["session_id"]],
        "run" or "script_run" => [row["session_id"], row["run_id"]],
        "extreme_q" => [row["session_id"], row["q"], row["measure"], row["subject"]],
        _ => FactTables.All.Single(f => f.Name + "_q" == table).KeyColumns(RollupLevel.Quarter).Select(name => row[name]).ToArray(),
    };

    internal StatisticsRow? Get(string table, params object?[] key)
    {
        _token.ThrowIfCancellationRequested();
        Observe(table, key[0]);
        var id = PathOf(table, key);
        if (_pending.TryGetValue(id, out var item)) return item;
        if (!_loaded.TryGetValue(id, out var doc)) _loaded.Add(id, doc = _store.Get(id));
        return doc is null ? null : StatisticsRow.Decode(doc.Content);
    }

    internal int CountSessions()
    {
        _token.ThrowIfCancellationRequested();
        // A status read needs only the journal keys. Avoid fetching and decoding every cursor.
        if (_pending.Count != 0) return Rows("journal").Count;
        Observe("journal", null);
        return _store.ListMetadata(Prefix("journal")).Count;
    }

    internal IReadOnlyList<StatisticsRow> Rows(string table, params ProfileFilter[] filters)
    {
        _token.ThrowIfCancellationRequested();
        // Even an empty scan observes possible inserts. Only an exact session filter bounds it.
        Observe(table, filters.FirstOrDefault(filter => filter.Field == "session_id" && filter.Comparison == ProfileComparison.Equal)?.Value);
        var prefix = Prefix(table);
        var matches = filters.Length == 0 ? _store.List(prefix) : _store.Query(prefix, filters);
        var result = new List<StatisticsRow>(matches.Count);
        foreach (var doc in matches)
        {
            _loaded.TryAdd(doc.Path, doc);
            if (!_pending.ContainsKey(doc.Path)) result.Add(StatisticsRow.Decode(doc.Content));
        }
        foreach (var (id, row) in _pending)
        {
            if (row is null || !id.StartsWith(prefix, StringComparison.Ordinal)) continue;
            if (filters.Length > 0)
            {
                using var json = JsonDocument.Parse(row.Encode());
                if (!filters.All(filter => filter.Matches(json.RootElement))) continue;
            }
            result.Add(row);
        }
        return result;
    }

    internal static IEnumerable<StatisticsRow> OrderRows(IEnumerable<StatisticsRow> rows, string[] fields)
    {
        var order = rows.OrderBy(_ => 0);
        foreach (var field in fields)
            order = order.ThenBy(row => row[field], Comparer<object?>.Create((a, b) =>
                a is string || b is string ? string.CompareOrdinal(a as string, b as string) : Nullable.Compare(a as long?, b as long?)));
        return order;
    }

    internal void AddFacts(FactTable table, string session, List<FactRow> facts)
    {
        if (facts.Count == 0) return;
        var name = table.Name + "_q";
        var fields = table.KeyColumns(RollupLevel.Quarter);
        var rows = facts.Select(fact => StatisticsRow.From(fields, [session, fact.Quarter, .. fact.Keys])).ToArray();
        Preload(name, rows);
        for (var index = 0; index < rows.Length; index++)
        {
            var row = rows[index];
            var previous = Get(name, Key(name, row));
            for (var i = 0; i < table.Measures.Length; i++)
            {
                var measure = table.Measures[i];
                var value = facts[index].Measures[i];
                var prior = previous?.Number(measure.Name) ?? 0;
                row[measure.Name] = previous is null ? value : measure.IsMax ? Math.Max(prior, value) : prior + value;
            }
            Put(name, row);
        }
    }

    internal void Preload(string table, IEnumerable<StatisticsRow> rows)
        => Load(rows.Select(row => PathOf(table, Key(table, row))));

    private void Load(IEnumerable<string> paths)
    {
        var ids = paths.Where(id => !_loaded.ContainsKey(id)).Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0) return;
        var docs = _store.GetMany(ids);
        for (var index = 0; index < ids.Length; index++) _loaded.Add(ids[index], docs[index]);
    }

    internal void Put(string table, StatisticsRow row)
    {
        var key = Key(table, row);
        if (!SharedProgress(table, row)) Observe(table, key[0]);
        _pending[PathOf(table, key)] = row;
    }

    // These are blind progress updates made by a catch-up. Reading either value, changing other
    // settings, or writing progress outside a catch-up still requires a whole-store transaction.
    private static bool SharedProgress(string table, StatisticsRow row)
        => table == "meta" && row.Text("key") is StatisticsStore.DataUpdatedKey or StatisticsStore.CompleteFromKey;

    internal void Delete(string table, params object?[] key)
    {
        Observe(table, key[0]);
        _pending[PathOf(table, key)] = null;
    }

    internal void RemoveSession(string session, HashSet<int> quarters)
    {
        foreach (var name in FactTables.All.Select(f => f.Name + "_q").Concat(["extreme_q", "run", "script_run"]))
        {
            foreach (var row in Rows(name, new ProfileFilter("session_id", session)))
            {
                if (row["q"] is long q) quarters.Add(checked((int)q));
                Delete(name, Key(name, row));
            }
        }
    }

    internal void Clear()
    {
        _global = _cleared = true;
        _pending.Clear();
        foreach (var doc in _store.ListMetadata(_root + Path.DirectorySeparatorChar))
        {
            if (doc.Path == _revision) continue;
            _loaded[doc.Path] = new(doc.Path, [], doc.Version, doc.LastWriteTimeUtc);
            _pending[doc.Path] = null;
        }
    }

    internal void Commit()
    {
        if (_pending.Count == 0 && !_cleared) return;
        var stamp = !_global && _session is not null ? PathOf("revision", [_session]) : null;
        if (stamp is null && _started != _head.Sequence) throw new ProfileConflictException();
        Load(stamp is null ? _pending.Keys : _pending.Keys.Append(stamp));
        var changes = new List<ProfileChange>(_pending.Count + 2);
        var progress = new List<string>(2);
        var metadata = Prefix("meta");
        foreach (var (id, row) in _pending)
        {
            if (stamp is not null && row is not null && id.StartsWith(metadata, StringComparison.Ordinal))
            {
                progress.Add(id);
                continue;
            }
            var previous = _loaded[id];
            if (row is null && previous is null) continue;
            changes.Add(new(id, row?.Encode(), previous?.Version ?? "", Json: true));
        }

        var head = _head;
        var fixedCount = changes.Count;
        for (var attempt = 0; ; attempt++)
        {
            _token.ThrowIfCancellationRequested();
            var next = checked(head.Sequence + 1);
            if (stamp is not null)
            {
                var previous = _loaded[stamp];
                if (RevisionHead.Read(previous).Sequence > _started) throw new ProfileConflictException();
                changes.Add(new(stamp, new StatisticsRow { ["Sequence"] = next }.Encode(), previous?.Version ?? "", Json: true));
                foreach (var id in progress) changes.Add(Progress(id));
            }
            var revision = new StatisticsRow { ["Sequence"] = next, ["Global"] = stamp is null ? next : head.Global };
            changes.Add(new(_revision, revision.Encode(), head.Version, Json: true));
            try
            {
                _store.Commit(changes);
                Revision = next;
                return;
            }
            catch (ProfileConflictException) when (stamp is not null && attempt < 15)
            {
                // Retry only the commit, never the reducer, archive operations or caller's callback.
                // The next conditional head write also detects races while refreshing these stamps.
                var refreshed = _store.GetMany([_revision, stamp, .. progress]);
                var latest = RevisionHead.Read(refreshed[0]);
                if (latest.Sequence <= head.Sequence || latest.Global > _started) throw;
                head = latest;
                _loaded[stamp] = refreshed[1];
                for (var i = 0; i < progress.Count; i++) _loaded[progress[i]] = refreshed[i + 2];
                changes.RemoveRange(fixedCount, changes.Count - fixedCount);
            }
        }
    }

    private ProfileChange Progress(string id)
    {
        var row = _pending[id]!;
        var previous = _loaded[id];
        // History is read newest first. An earlier boundary (zero for all history) is further
        // along, whereas the data timestamp moves forward. Only a global write can reset either.
        if (previous is not null
            && long.TryParse(StatisticsRow.Decode(previous.Content).Text("value"), CultureInfo.InvariantCulture, out var saved)
            && long.TryParse(row.Text("value"), CultureInfo.InvariantCulture, out var proposed)
            && (row.Text("key") == StatisticsStore.DataUpdatedKey ? saved > proposed : saved < proposed))
            return new(id, previous.Content, previous.Version, Json: true);
        return new(id, row.Encode(), previous?.Version ?? "", Json: true);
    }
}
