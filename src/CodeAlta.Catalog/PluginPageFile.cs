using System.Globalization;
using System.Runtime.ExceptionServices;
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

    internal static string HeadPath(string databasePath) => Path.Combine(databasePath, "plugin-sql", "head.json");

    internal PluginPageFile(IProfileDocuments store, string databasePath)
    {
        _store = store;
        _root = databasePath;
        var item = store.Get(HeadPath(_root));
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
        => Path.Combine(_root, "plugin-sql", "pages", index.ToString("D10", CultureInfo.InvariantCulture) + ".json");

    private byte[] Page(long index)
    {
        if (_dirty.TryGetValue(index, out var staged)) return staged;
        if (index >= _head.Length / PageSize) return new byte[PageSize];
        var item = _store.Get(PagePath(index));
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

    internal void Commit(IReadOnlyList<ProfileChange>? pluginDeletes = null)
    {
        ThrowIfFailed();
        if (_dirty.Count == 0 && Length == _head.Length && pluginDeletes is not { Count: > 0 }) return;
        if (Length <= 0 || Length % PageSize != 0) throw new InvalidDataException("Incomplete plugin database write.");
        var next = new PluginSqlHead(checked(_head.Revision + 1), Length);
        var changes = new List<ProfileChange>(_dirty.Count + 1)
        {
            new(HeadPath(_root), JsonSerializer.SerializeToUtf8Bytes(next, PluginSqlJson.Default.PluginSqlHead), _version, Json: true)
        };
        foreach (var (index, bytes) in _dirty)
        {
            var page = new PluginSqlPage(next.Revision, bytes);
            changes.Add(new(PagePath(index), JsonSerializer.SerializeToUtf8Bytes(page, PluginSqlJson.Default.PluginSqlPage), Json: true));
        }
        for (var index = Length / PageSize; index < _head.Length / PageSize; index++)
            changes.Add(new(PagePath(index), null));
        if (pluginDeletes is not null) changes.AddRange(pluginDeletes);
        _store.Commit(changes);
    }
}

internal sealed record PluginSqlHead(long Revision, long Length);
internal sealed record PluginSqlPage(long Revision, byte[] Bytes);

[JsonSerializable(typeof(PluginSqlHead))]
[JsonSerializable(typeof(PluginSqlPage))]
internal sealed partial class PluginSqlJson : JsonSerializerContext;
