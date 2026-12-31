using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodeAlta.Core.Storage;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugins;

// Document IDs are case insensitive on some providers. Hash the exact ID and runtime owner,
// retaining their original spelling alongside the queryable value.
internal sealed class DocumentPluginRecords(PluginDocumentScope scope, string owner) : IPluginRecordBackend
{
    private readonly string _root = Path.Combine(scope.Root, "records", Key(owner));

    private static string Key(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private string PathFor(string collection, string id) => Path.Combine(_root, collection, Key(id) + ".json");

    public ValueTask<PluginRecordData?> GetAsync(string collection, string id, CancellationToken cancellationToken)
        => new(Task.Run(() =>
        {
            var document = scope.Store.Get(PathFor(collection, id));
            return document is null ? null : Read(document, collection);
        }, cancellationToken));

    public ValueTask<IReadOnlyList<PluginRecordData>> QueryAsync(string collection, ProfileFilter[] filters, CancellationToken cancellationToken)
        => new(Task.Run<IReadOnlyList<PluginRecordData>>(() =>
        {
            var prefix = Path.Combine(_root, collection) + Path.DirectorySeparatorChar;
            // Provider string ordering can differ from .NET ordinal ordering. Evaluate string
            // ranges on the results of the other predicates to avoid losing valid matches.
            var predicates = filters
                .Where(static filter => filter.Value is not string ||
                    filter.Comparison is ProfileComparison.Equal or ProfileComparison.StartsWith)
                .Select(static filter => filter with { Field = "Value." + filter.Field }).ToArray();
            var matches = new List<PluginRecordData>();
            foreach (var document in scope.Store.Query(prefix, predicates))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var record = Read(document, collection);
                // Disambiguate missing values and type coercion in provider indexes.
                if (filters.All(filter => filter.Matches(record.Value))) matches.Add(record);
            }
            matches.Sort(static (left, right) => string.CompareOrdinal(left.Id, right.Id));
            return matches;
        }, cancellationToken));

    public ValueTask<IReadOnlyList<string?>> CommitAsync(IReadOnlyList<PluginRecordChange> changes, CancellationToken cancellationToken)
        => new(Task.Run(() =>
        {
            var batch = new ProfileChange[changes.Count];
            for (var index = 0; index < changes.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var change = changes[index];
                var bytes = change.Value is { } value
                    ? JsonSerializer.SerializeToUtf8Bytes(new StoredPluginRecord(owner, change.Collection, change.Id, value),
                        PluginRecordJson.Default.StoredPluginRecord)
                    : null;
                batch[index] = new(PathFor(change.Collection, change.Id), bytes, change.ExpectedVersion, Json: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            return scope.Store.Commit(batch);
        }, cancellationToken));

    private PluginRecordData Read(ProfileDocument document, string collection)
    {
        var record = JsonSerializer.Deserialize(document.Content, PluginRecordJson.Default.StoredPluginRecord);
        if (record is null || record.Plugin != owner || record.Collection != collection || string.IsNullOrWhiteSpace(record.Id)
            || record.Value.ValueKind != JsonValueKind.Object || PathFor(collection, record.Id) != document.Path)
            throw new InvalidDataException("A plugin record does not match its stored identity.");
        return new(record.Id, record.Value, document.Version);
    }
}

internal sealed record StoredPluginRecord(string Plugin, string Collection, string Id, JsonElement Value);

[JsonSerializable(typeof(StoredPluginRecord))]
internal sealed partial class PluginRecordJson : JsonSerializerContext;
