using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using CodeAlta.Core.Storage;

namespace CodeAlta.Server.Storage.Documents;

// Read only the keys and collections used by this operation. Queries include staged inserts,
// replacements and deletes, so checks made later in the same transaction see earlier decisions.
internal sealed class CoordinatorTransaction(CoordinatorDocuments database, ProfileDocument head, TimeProvider time)
{
    private readonly Dictionary<string, ProfileChange> _changes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _versions = new(StringComparer.Ordinal);
    private CoordinatorHead _state = CoordinatorDocuments.ReadHead(head);

    internal CoordinatorHead Head => _state;
    private static JsonTypeInfo<T> Info<T>() => (JsonTypeInfo<T>)CoordinatorJson.Default.GetTypeInfo(typeof(T))!;
    private string Prefix<T>() => Path.Combine(database.Root, typeof(T).Name.ToLowerInvariant()) + Path.DirectorySeparatorChar;

    // IDs can contain path separators, user-controlled text or values with significant case.
    private string PathFor<T>(params object[] keys)
    {
        var builder = new StringBuilder();
        foreach (var key in keys)
        {
            ArgumentNullException.ThrowIfNull(key);
            var text = Convert.ToString(key, CultureInfo.InvariantCulture)!;
            builder.Append(CultureInfo.InvariantCulture, $"{text.Length}:{text}");
        }
        return Prefix<T>() + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))) + ".json";
    }

    private T Decode<T>(string path, byte[] bytes) where T : class
    {
        var record = JsonSerializer.Deserialize(bytes, Info<T>()) ?? throw new InvalidDataException("Null coordinator record.");
        if (PathFor<T>(CoordinatorKeys.Of(record)) != path) throw new InvalidDataException("Unexpected coordinator record identity.");
        return record;
    }

    internal T? Get<T>(params object[] keys) where T : class
    {
        var path = PathFor<T>(keys);
        if (_changes.TryGetValue(path, out var change)) return change.Content is null ? null : Decode<T>(path, change.Content);
        var doc = database.Store.Get(path);
        _versions[path] = doc?.Version ?? "";
        return doc is null ? null : Decode<T>(path, doc.Content);
    }

    internal IEnumerable<T> Org<T>(string organizationId) where T : class => Find<T>("OrganizationId", organizationId);

    internal IEnumerable<T> Find<T>(string? field = null, string? value = null) where T : class
    {
        var prefix = Prefix<T>();
        var docs = field is null ? database.Store.List(prefix) : database.Store.Query(prefix, new ProfileFilter(field, value));
        var result = new List<T>();
        foreach (var doc in docs)
        {
            if (_changes.ContainsKey(doc.Path)) continue;
            _versions[doc.Path] = doc.Version;
            Add(doc.Path, doc.Content);
        }
        foreach (var (path, change) in _changes)
            if (change.Content is not null && path.StartsWith(prefix, StringComparison.Ordinal)) Add(path, change.Content);
        return result;

        void Add(string path, byte[] data)
        {
            if (field is not null)
            {
                using var json = JsonDocument.Parse(data);
                if (json.RootElement.GetProperty(field).GetString() != value) return;
            }
            result.Add(Decode<T>(path, data));
        }
    }

    internal void Put<T>(T record) where T : class
    {
        if (record is OrganizationRecord organization) _state = _state with { OrganizationId = organization.Id };
        var path = PathFor<T>(CoordinatorKeys.Of(record));
        _changes[path] = new(path, JsonSerializer.SerializeToUtf8Bytes(record, Info<T>()), _versions.GetValueOrDefault(path), Json: true);
    }

    internal void Delete<T>(T record) where T : class
    {
        var path = PathFor<T>(CoordinatorKeys.Of(record));
        var expected = _versions.GetValueOrDefault(path);
        if (expected == "") _changes.Remove(path);
        else _changes[path] = new(path, null, expected);
    }

    internal int Remove<T>(string field, string value) where T : class
    {
        var count = 0;
        foreach (var record in Find<T>(field, value))
        {
            Delete(record);
            count++;
        }
        return count;
    }

    internal void Audit(AuditEntry? entry)
    {
        if (entry is null) return;
        var sequence = checked(_state.AuditSequence + 1);
        var at = DateTimeOffset.FromUnixTimeMilliseconds(time.GetUtcNow().ToUnixTimeMilliseconds());
        var hash = AuditChain.ComputeHash(_state.AuditHash, sequence, at, entry);
        Put(new AuditRecord(sequence, at, entry, _state.AuditHash, hash));
        _state = _state with { AuditSequence = sequence, AuditHash = hash };
    }

    // Audit sequences are contiguous. Read pages in order by ID so an unfiltered request for
    // the most recent events need not load the history of the entire server.
    internal IEnumerable<AuditRecord> AuditPage(long? after, long? before, bool newest, int limit)
    {
        var low = Math.Max(0, after ?? 0);
        var high = before is { } end ? Math.Min(_state.AuditSequence, Math.Max(1, end) - 1) : _state.AuditSequence;
        while (high > low)
        {
            var count = (int)Math.Min(high - low, Math.Min(256, limit));
            var keys = new string[count];
            for (var i = 0; i < count; i++)
                keys[i] = PathFor<AuditRecord>(newest ? high - i : low + i + 1);
            foreach (var doc in database.Store.GetMany(keys))
                if (doc is not null) yield return Decode<AuditRecord>(doc.Path, doc.Content);
            if (newest) high -= count;
            else low += count;
        }
    }

    internal void CheckVersion()
    {
        if (database.Store.Stat(head.Path)?.Version != head.Version) throw new ProfileConflictException();
    }

    internal void Complete(bool write)
    {
        if (_changes.Count == 0)
        {
            CheckVersion();
            return;
        }

        if (!write) throw new InvalidOperationException("A read operation attempted to change coordinator state.");
        var state = CoordinatorDocuments.Serialize(_state with { Revision = Guid.NewGuid() });
        database.Store.Commit([new(head.Path, state, head.Version, Json: true), .. _changes.Values]);
    }
}
