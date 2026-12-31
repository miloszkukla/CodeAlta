using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodeAlta.Core.Storage;

/// <summary>
/// A profile's document log. Each write publishes formatted text and its cursor together. A fixed number
/// of bounded slots keeps retention independent of the number of processes that append to the same log.
/// </summary>
public sealed class ProfileLog
{
    private const int SlotCharacters = 8192;
    private const int Page = 64;
    private readonly IProfileDocuments _documents;
    private readonly string _path;
    private readonly int _capacity;
    private readonly Lock _gate = new();
    private (long Sequence, string Version)? _head;

    internal ProfileLog(IProfileDocuments documents, string path, int capacity = 8192)
    {
        _documents = documents;
        _path = Path.GetFullPath(path);
        _capacity = capacity;
    }

    /// <summary>Returns the document log for a logical log path, or null for a local file.</summary>
    public static ProfileLog? For(string path)
        => ProfileDocuments.For(path) is { } documents ? new ProfileLog(documents, path) : null;

    /// <summary>Buffers the application's UTF-8 output until the logging framework flushes its batch.</summary>
    public Stream OpenWriter() => new BatchStream(this);

    /// <summary>Appends already formatted text. A stale writer retries at the new end of the log.</summary>
    public void Append(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0) return;
        lock (_gate)
        {
            for (var attempt = 0; ; attempt++)
            {
                var (sequence, version) = _head ?? ReadHead();
                var changes = new List<ProfileChange>();
                // Even a single oversized batch cannot address a slot twice in the same commit.
                var offset = Math.Max(0, text.Length - _capacity * (SlotCharacters - 1));
                if (offset > 0 && char.IsLowSurrogate(text[offset])) offset++;
                while (offset < text.Length)
                {
                    var count = Math.Min(SlotCharacters, text.Length - offset);
                    if (offset + count < text.Length && char.IsHighSurrogate(text[offset + count - 1])) count--;
                    sequence++;
                    var expectedVersion = sequence <= _capacity ? "" : null;
                    changes.Add(new(Slot(sequence), Encode(sequence, text.Substring(offset, count)), expectedVersion, Json: true));
                    offset += count;
                }
                changes.Add(new(Head, Encode(sequence, ""), version, Json: true));
                try
                {
                    var versions = _documents.Commit(changes);
                    _head = (sequence, versions[^1]!);
                    return;
                }
                catch (ProfileConflictException) when (attempt < 7)
                {
                    _head = null;
                }
            }
        }
    }

    /// <summary>Returns the last lines and the exact cursor for following them, or null for an absent log.</summary>
    public string? ReadTail(int lines, out long cursor)
    {
        cursor = ReadHead().Sequence;
        if (cursor == 0) return null;
        if (lines <= 0) return "";
        var first = Math.Max(1, cursor - _capacity + 1);
        var tail = new Stack<string>();
        var isLast = true;
        for (var end = cursor; end >= first; end -= Page)
        {
            var page = Read(Math.Max(first, end - Page + 1), end);
            for (var i = page.Length - 1; i >= 0; i--)
            {
                var text = page[i];
                for (var index = text.Length - 1; index >= 0; index--)
                {
                    if (!isLast && text[index] == '\n' && --lines == 0)
                    {
                        tail.Push(text[(index + 1)..]);
                        return string.Concat(tail);
                    }
                    isLast = false;
                }
                tail.Push(text);
            }
        }
        return string.Concat(tail);
    }

    /// <summary>Reads one page after the supplied cursor, advancing it past the returned text.</summary>
    public string ReadAfter(ref long cursor)
    {
        var last = ReadHead().Sequence;
        if (cursor > last) cursor = 0; // A removed log can be started again.
        if (last == cursor) return "";
        var first = Math.Max(cursor + 1, last - _capacity + 1);
        var end = Math.Min(last, first + Page - 1);
        var text = string.Concat(Read(first, end));
        cursor = end;
        return text;
    }

    private string[] Read(long first, long last)
    {
        var paths = new string[last - first + 1];
        for (var index = 0; index < paths.Length; index++) paths[index] = Slot(first + index);
        var documents = _documents.GetMany(paths);
        var result = new string[paths.Length];
        // A slow reader can be overtaken by a full rotation. Never present newer text at an old cursor.
        for (var index = 0; index < paths.Length; index++)
        {
            var entry = documents[index] is { } item ? Decode(item) : null;
            result[index] = entry?.Sequence == first + index ? entry.Text : "";
        }
        return result;
    }

    private string Head => Path.Combine(_path, "head");
    private string Slot(long sequence) => Path.Combine(_path, (sequence % _capacity).ToString(CultureInfo.InvariantCulture));

    private (long Sequence, string Version) ReadHead()
        => _documents.Get(Head) is { } head ? (Decode(head).Sequence, head.Version) : (0, "");

    private static byte[] Encode(long sequence, string text)
        => JsonSerializer.SerializeToUtf8Bytes(new ProfileLogBatch(sequence, text), ProfileLogJson.Default.ProfileLogBatch);

    private static ProfileLogBatch Decode(ProfileDocument document)
        => JsonSerializer.Deserialize(document.Content, ProfileLogJson.Default.ProfileLogBatch)
           ?? throw new InvalidDataException("A profile log batch is invalid.");

    private sealed class BatchStream(ProfileLog log) : MemoryStream
    {
        public override void Flush()
        {
            if (Length == 0) return;
            var text = Encoding.UTF8.GetString(GetBuffer(), 0, (int)Length);
            SetLength(0);
            try { log.Append(text); }
            catch (Exception failure) when (failure is IOException or InvalidDataException or JsonException or UnauthorizedAccessException
                or HttpRequestException or ObjectDisposedException or OperationCanceledException or TimeoutException)
            {
                // Match the file writer's Ignore policy. Never report a failed log write through the log itself.
            }
        }

        protected override void Dispose(bool disposing)
        {
            try { if (disposing && CanWrite) Flush(); }
            finally { base.Dispose(disposing); }
        }
    }
}

internal sealed record ProfileLogBatch(long Sequence, string Text);

[JsonSerializable(typeof(ProfileLogBatch))]
internal sealed partial class ProfileLogJson : JsonSerializerContext;
