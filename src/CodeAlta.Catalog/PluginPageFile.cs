using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodeAlta.Core.Storage;

namespace CodeAlta.Catalog;

// One plugin SQL callback. SQLite owns its normal read cache. We only stage pages dirtied by
// this operation. A failed operation drops its staging area without publishing any changes.
internal sealed class PluginPageFile
{
    internal const int PageSize = 16 * 1024;
    private readonly IProfileDocuments _store;
    private readonly string _root;
    private readonly PluginSqlHead _head;
    private readonly string _version;
    private readonly Dictionary<long, byte[]> _dirty = [];
    private ExceptionDispatchInfo? _failure;
    private ProfileDocument? _firstPage;
    private long _lastRead = -1;
    private long _windowStart;
    private IReadOnlyList<ProfileDocument?> _window = [];

    // Source plugin keys can contain path separators, punctuation and case-sensitive type names.
    // Hash the full owner, independently of the shorter prefix used in SQL identifiers.
    internal static string Root(string databasePath, string owner)
        => Path.Combine(databasePath, "plugin-sql", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(owner))));

    internal static string HeadPath(string root) => Path.Combine(root, "head.json");

    internal static bool HasSharedDatabase(IProfileDocuments store, string databasePath)
    {
        var root = Path.Combine(databasePath, "plugin-sql");
        if (store.Stat(HeadPath(root)) is not null)
        {
            // An older host may have opened a new profile and created a second, shared database.
            if (store.ListMetadata(Path.Combine(root, "owners") + Path.DirectorySeparatorChar).Count != 0)
                throw new InvalidDataException("This profile has both shared and per-plugin SQL databases. Reconcile them before using SQL plugins.");
            return true;
        }
        if (store.Stat(Path.Combine(root, "pages", "0000000000.json")) is not null)
            throw new InvalidDataException("A shared plugin SQL page exists without its header.");
        return false;
    }

    // ListTablesAsync receives only the table prefix. Publish its owner alongside the migration.
    private static string OwnerPath(string databasePath, string prefix)
    {
        if (prefix.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_')) throw new ArgumentException("Invalid plugin prefix.", nameof(prefix));
        return Path.Combine(databasePath, "plugin-sql", "owners", prefix.ToLowerInvariant() + ".json");
    }

    internal static string? FindOwner(IProfileDocuments store, string databasePath, string prefix, List<ProfileChange>? deletes = null)
    {
        var item = store.Get(OwnerPath(databasePath, prefix));
        if (item is null) return null;
        var entry = JsonSerializer.Deserialize(item.Content, PluginSqlJson.Default.PluginSqlOwner);
        if (entry?.Owner?.StartsWith("plugin:", StringComparison.Ordinal) != true)
            throw new InvalidDataException("Invalid plugin SQL owner.");
        deletes?.Add(new(item.Path, null, item.Version));
        return entry.Owner;
    }

    internal static ProfileChange RegisterOwner(string databasePath, string prefix, string owner)
        => new(OwnerPath(databasePath, prefix),
            JsonSerializer.SerializeToUtf8Bytes(new PluginSqlOwner(owner), PluginSqlJson.Default.PluginSqlOwner), "", Json: true);

    internal PluginPageFile(IProfileDocuments store, string root)
    {
        _store = store;
        _root = root;
        var item = store.Get(HeadPath(_root));
        if (item is null && store.Stat(PagePath(0)) is not null)
        {
            // A concurrent first migration can publish between these reads. Otherwise fail closed.
            if (store.Stat(HeadPath(_root)) is not null) throw new ProfileConflictException();
            throw new InvalidDataException("A plugin SQL page exists without its header.");
        }
        _version = item?.Version ?? "";
        _head = item is null ? new(0, 0) : JsonSerializer.Deserialize(item.Content, PluginSqlJson.Default.PluginSqlHead)
            ?? throw new InvalidDataException("Missing plugin SQL header.");
        if (item is not null && (_head.Revision <= 0 || _head.Length <= 0 || _head.Length % PageSize != 0
            || _head.Length / PageSize > uint.MaxValue))
            throw new InvalidDataException("Invalid plugin SQL header.");
        Length = _head.Length;
    }

    internal long Length { get; private set; }
    internal bool ReadOnly { get; set; }
    internal void Fail(Exception error) => _failure ??= ExceptionDispatchInfo.Capture(error);
    internal void ThrowIfFailed() => _failure?.Throw();

    private string PagePath(long index)
        => Path.Combine(_root, "pages", index.ToString("D10", CultureInfo.InvariantCulture) + ".json");

    // SQLite probes page zero several times when opening a connection. After two contiguous
    // data reads, fetch at most 128 KiB per round trip. Validate each page only when consumed.
    private ProfileDocument? LoadPage(long index)
    {
        if (index == 0) return _firstPage ??= _store.Get(PagePath(0));
        var sequential = index == _lastRead + 1;
        _lastRead = index;
        var offset = index - _windowStart;
        if (offset >= 0 && offset < _window.Count) return _window[(int)offset];
        if (!sequential) return _store.Get(PagePath(index));
        var count = (int)Math.Min(8, _head.Length / PageSize - index);
        _window = _store.GetMany(Enumerable.Range(0, count).Select(i => PagePath(index + i)).ToArray());
        _windowStart = index;
        return _window[0];
    }

    private byte[] Page(long index)
    {
        if (_dirty.TryGetValue(index, out var staged)) return staged;
        if (index >= _head.Length / PageSize) return new byte[PageSize];
        var item = LoadPage(index);
        if (item is null)
        {
            if (_store.Stat(HeadPath(_root))?.Version != _version) throw new ProfileConflictException();
            throw new InvalidDataException("A committed plugin SQL page is missing.");
        }
        var page = JsonSerializer.Deserialize(item.Content, PluginSqlJson.Default.PluginSqlPage);
        if (page is not { Revision: > 0, Bytes.Length: PageSize })
            throw new InvalidDataException("Invalid plugin SQL page.");
        // A peer may have published while the callback was running. Never feed SQLite a
        // mixture of versions or automatically replay a plugin's user code.
        if (page.Revision > _head.Revision) throw new ProfileConflictException();
        return page.Bytes;
    }

    internal bool Read(long offset, Span<byte> destination)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        while (!destination.IsEmpty && offset < Length)
        {
            var start = (int)(offset % PageSize);
            var count = (int)Math.Min(Math.Min(destination.Length, PageSize - start), Length - offset);
            Page(offset / PageSize).AsSpan(start, count).CopyTo(destination);
            destination = destination[count..];
            offset += count;
        }
        // SQLite requires the unread suffix to be zeroed even on SQLITE_IOERR_SHORT_READ.
        destination.Clear();
        return destination.IsEmpty;
    }

    internal void Write(long offset, ReadOnlySpan<byte> source)
    {
        if (ReadOnly) throw new IOException("Cannot change a read-only plugin database.");
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        while (!source.IsEmpty)
        {
            var index = offset / PageSize;
            var start = (int)(offset % PageSize);
            var count = Math.Min(source.Length, PageSize - start);
            var bytes = count == PageSize ? new byte[PageSize] : Page(index);
            source[..count].CopyTo(bytes.AsSpan(start));
            _dirty[index] = bytes;
            offset = checked(offset + count);
            source = source[count..];
        }
        Length = Math.Max(Length, offset);
    }

    internal void Truncate(long length)
    {
        if (ReadOnly || length < 0 || length % PageSize != 0 || length > Length)
            throw new IOException("Invalid plugin database truncation.");
        foreach (var index in _dirty.Keys.Where(index => index >= length / PageSize).ToArray()) _dirty.Remove(index);
        Length = length;
    }

    internal void Commit(IReadOnlyList<ProfileChange>? pluginChanges = null)
    {
        ThrowIfFailed();
        if (_dirty.Count == 0 && Length == _head.Length && pluginChanges is not { Count: > 0 }) return;
        if (Length <= 0 || Length % PageSize != 0) throw new InvalidDataException("Incomplete plugin database write.");
        var next = new PluginSqlHead(checked(_head.Revision + 1), Length);
        var changes = new List<ProfileChange>(_dirty.Count + 1)
        {
            new(HeadPath(_root), JsonSerializer.SerializeToUtf8Bytes(next, PluginSqlJson.Default.PluginSqlHead), _version, Json: true)
        };
        foreach (var (index, bytes) in _dirty)
        {
            var page = new PluginSqlPage(next.Revision, bytes);
            var expected = index >= _head.Length / PageSize ? "" : index == 0 ? _firstPage?.Version : null;
            changes.Add(new(PagePath(index), JsonSerializer.SerializeToUtf8Bytes(page, PluginSqlJson.Default.PluginSqlPage), expected, Json: true));
        }
        for (var index = Length / PageSize; index < _head.Length / PageSize; index++)
            changes.Add(new(PagePath(index), null));
        if (pluginChanges is not null) changes.AddRange(pluginChanges);
        _store.Commit(changes);
    }
}

internal sealed record PluginSqlOwner(string Owner);
internal sealed record PluginSqlHead(long Revision, long Length);
internal sealed record PluginSqlPage(long Revision, byte[] Bytes);

[JsonSerializable(typeof(PluginSqlOwner))]
[JsonSerializable(typeof(PluginSqlHead))]
[JsonSerializable(typeof(PluginSqlPage))]
internal sealed partial class PluginSqlJson : JsonSerializerContext;
