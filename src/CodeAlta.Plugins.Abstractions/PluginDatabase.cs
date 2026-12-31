using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using CodeAlta.Core.Storage;

namespace CodeAlta.Plugins.Abstractions;

/// <summary>Versioned records scoped to one plugin in the current profile.</summary>
public interface IPluginDatabase
{
    /// <summary>Whether this host supports durable plugin records.</summary>
    bool HasDatabase { get; }

    /// <summary>Opens a typed collection. Use a lowercase ASCII name and source-generated JSON metadata.</summary>
    /// <exception cref="InvalidOperationException">The host has no database.</exception>
    /// <exception cref="ArgumentException">The collection name is invalid.</exception>
    PluginCollection<T> Collection<T>(string name, JsonTypeInfo<T> typeInfo);

    /// <summary>
    /// Applies changes from this plugin's collections atomically. Returns the new versions in input
    /// order, with null for deletions. A failure to match a version rejects the whole batch.
    /// </summary>
    /// <exception cref="ArgumentException">A change belongs to another database or repeats a key.</exception>
    /// <exception cref="InvalidOperationException">The host has no database.</exception>
    /// <exception cref="ProfileConflictException">A record changed since it was read.</exception>
    ValueTask<IReadOnlyList<string?>> CommitAsync(IReadOnlyList<PluginRecordChange> changes, CancellationToken cancellationToken = default);
}

/// <summary>A snapshot of a record. Pass its opaque version to a conditional write or delete.</summary>
public sealed record PluginRecord<T>(string Id, T Value, string Version);

/// <summary>A pending put or delete created by a typed collection. Pass it to <see cref="IPluginDatabase.CommitAsync"/>.</summary>
public sealed class PluginRecordChange
{
    internal PluginRecordChange(IPluginDatabase database, string collection, string id, JsonElement? value, string? expectedVersion)
        => (Database, Collection, Id, Value, ExpectedVersion) = (database, collection, id, value, expectedVersion);

    internal IPluginDatabase Database { get; }
    internal string Collection { get; }
    internal string Id { get; }
    internal JsonElement? Value { get; }
    internal string? ExpectedVersion { get; }
}

/// <summary>
/// A collection of JSON objects with case-sensitive IDs. A null expected version allows an
/// unconditional write or delete. A version returned by the host requires an exact match.
/// An empty version is valid only for a put and requires an absent record.
/// </summary>
public sealed class PluginCollection<T>
{
    private static readonly System.Text.UTF8Encoding StrictUtf8 = new(false, true);
    private readonly IPluginDatabase _database;
    private readonly IPluginRecordBackend _backend;
    private readonly string _name;
    private readonly JsonTypeInfo<T> _type;
    private readonly CancellationToken _lifetime;

    internal PluginCollection(IPluginDatabase database, IPluginRecordBackend backend, string name, JsonTypeInfo<T> typeInfo, CancellationToken lifetime)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Length > 100 || !char.IsAsciiLetterLower(name[0]) ||
            name.Any(c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '_'))
            throw new ArgumentException("Use a lowercase letter followed by lowercase letters, digits or underscores, up to 100 characters.", nameof(name));
        (_database, _backend, _name, _type, _lifetime) = (database, backend, name, typeInfo, lifetime);
    }

    /// <summary>Gets a single record by ID, or null when absent.</summary>
    public async ValueTask<PluginRecord<T>?> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        ValidateId(id);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime, cancellationToken);
        linked.Token.ThrowIfCancellationRequested();
        var record = await _backend.GetAsync(_name, id, linked.Token).ConfigureAwait(false);
        return record is null ? null : Materialize(record);
    }

    /// <summary>
    /// Returns records matching all predicates, ordered by ID. Use serialized property names for fields.
    /// An empty list selects the whole collection. Supports equality, prefix and range comparisons.
    /// </summary>
    /// <exception cref="ArgumentException">A filter is invalid or uses full-text search.</exception>
    public async ValueTask<IReadOnlyList<PluginRecord<T>>> QueryAsync(IReadOnlyList<ProfileFilter> filters, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filters);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime, cancellationToken);
        linked.Token.ThrowIfCancellationRequested();
        var predicates = filters.ToArray();
        foreach (var filter in predicates)
        {
            ArgumentNullException.ThrowIfNull(filter);
            filter.Validate();
            if (filter.Comparison is ProfileComparison.Search or ProfileComparison.SearchAny)
                throw new ArgumentException("Plugin record filters do not support full-text search.", nameof(filters));
        }
        var records = await _backend.QueryAsync(_name, predicates, linked.Token).ConfigureAwait(false);
        return records.Select(Materialize).ToArray();
    }

    /// <summary>Captures a snapshot of the value for a later atomic batch.</summary>
    /// <exception cref="ArgumentException">The ID is invalid or the value does not serialize to an object.</exception>
    public PluginRecordChange Put(string id, T value, string? expectedVersion = null)
    {
        ValidateId(id);
        ArgumentNullException.ThrowIfNull(value);
        var item = JsonSerializer.SerializeToElement(value, _type);
        if (item.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("A plugin record must serialize to a JSON object.", nameof(value));
        return new(_database, _name, id, item, expectedVersion);
    }

    /// <summary>Prepares a deletion for a later atomic batch.</summary>
    /// <exception cref="ArgumentException">The ID is invalid or the version is empty.</exception>
    public PluginRecordChange Delete(string id, string? expectedVersion = null)
    {
        ValidateId(id);
        if (expectedVersion is "")
            throw new ArgumentException("An empty version is only valid when creating a record.", nameof(expectedVersion));
        return new(_database, _name, id, null, expectedVersion);
    }

    /// <summary>Stores an object and returns its new version.</summary>
    /// <exception cref="ProfileConflictException">The expected version did not match.</exception>
    public async ValueTask<string> PutAsync(string id, T value, string? expectedVersion = null, CancellationToken cancellationToken = default)
    {
        var versions = await _database.CommitAsync([Put(id, value, expectedVersion)], cancellationToken).ConfigureAwait(false);
        return versions[0] ?? throw new InvalidDataException("A stored record has no version.");
    }

    /// <summary>Deletes an object, optionally checking its version.</summary>
    /// <exception cref="ArgumentException">The ID is invalid or the version is empty.</exception>
    /// <exception cref="ProfileConflictException">The expected version did not match.</exception>
    public async ValueTask DeleteAsync(string id, string? expectedVersion = null, CancellationToken cancellationToken = default)
        => await _database.CommitAsync([Delete(id, expectedVersion)], cancellationToken).ConfigureAwait(false);

    private PluginRecord<T> Materialize(PluginRecordData item)
        => new(item.Id, item.Value.Deserialize(_type) ?? throw new InvalidDataException("A stored record was null."), item.Version);

    private void ValidateId(string id)
    {
        _lifetime.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (id.Contains('\0'))
            throw new ArgumentException("Invalid record ID.", nameof(id));
        _ = StrictUtf8.GetByteCount(id);
    }
}

internal sealed record PluginRecordData(string Id, JsonElement Value, string Version);

internal interface IPluginRecordBackend
{
    ValueTask<PluginRecordData?> GetAsync(string collection, string id, CancellationToken cancellationToken);
    ValueTask<IReadOnlyList<PluginRecordData>> QueryAsync(string collection, ProfileFilter[] filters, CancellationToken cancellationToken);
    ValueTask<IReadOnlyList<string?>> CommitAsync(IReadOnlyList<PluginRecordChange> changes, CancellationToken cancellationToken);
}

/// <summary>Database service supplied by a host without application storage.</summary>
public sealed class NoopPluginDatabase : IPluginDatabase
{
    /// <summary>Gets the shared stateless instance.</summary>
    public static NoopPluginDatabase Instance { get; } = new();

    /// <inheritdoc />
    public bool HasDatabase => false;

    /// <inheritdoc />
    public PluginCollection<T> Collection<T>(string name, JsonTypeInfo<T> typeInfo) => throw CreateException();

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<string?>> CommitAsync(IReadOnlyList<PluginRecordChange> changes, CancellationToken cancellationToken = default)
        => throw CreateException();

    private static InvalidOperationException CreateException()
        => new("This host has no application database. Check IPluginServices.Database.HasDatabase before using it.");
}
