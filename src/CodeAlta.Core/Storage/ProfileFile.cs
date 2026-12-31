using System.Text;

namespace CodeAlta.Core.Storage;

/// <summary>
/// Accesses one named profile item through its registered document store, with the normal file operations
/// for local paths. A remote stream holds only the item being edited. Flushing it commits a conditional
/// write, so concurrent journal appends cannot silently replace one another.
/// </summary>
public static class ProfileFile
{
    private static readonly UTF8Encoding Utf8 = new(false);

    /// <summary>Whether this path belongs to a document provider.</summary>
    public static bool IsRemote(string path) => ProfileDocuments.For(path) is not null;

    /// <summary>Returns the current metadata or null if absent.</summary>
    public static ProfileFileInfo? Stat(string path)
    {
        if (ProfileDocuments.For(path) is { } documents) return documents.Stat(path);
        var file = new FileInfo(path);
        return file.Exists ? new(file.FullName, file.Length, file.LastWriteTimeUtc, "") : null;
    }

    /// <summary>Tests for an item without reading its contents.</summary>
    public static bool Exists(string? path)
        => !string.IsNullOrEmpty(path) && (ProfileDocuments.For(path) is { } documents ? documents.Stat(path) is not null : File.Exists(path));

    /// <summary>Gets the length in bytes.</summary>
    public static long Length(string path) => Stat(path)?.Length ?? throw Missing(path);

    /// <summary>Gets the modification time or the file system's missing timestamp.</summary>
    public static DateTime GetLastWriteTimeUtc(string path)
        => ProfileDocuments.For(path) is { } documents
            ? documents.Stat(path)?.LastWriteTimeUtc ?? DateTime.FromFileTimeUtc(0) : File.GetLastWriteTimeUtc(path);

    /// <summary>Sets the modification time, retaining the current bytes.</summary>
    public static void SetLastWriteTimeUtc(string path, DateTime lastWriteTimeUtc)
    {
        if (ProfileDocuments.For(path) is not { } documents) { File.SetLastWriteTimeUtc(path, lastWriteTimeUtc); return; }
        var original = documents.Get(path) ?? throw Missing(path);
        documents.Commit([new(path, original.Content, original.Version, ModifiedUtc: lastWriteTimeUtc)]);
    }

    /// <summary>Document paths contain no device files or symbolic links.</summary>
    public static FileAttributes GetAttributes(string path)
    {
        if (!IsRemote(path)) return File.GetAttributes(path);
        if (Exists(path)) return FileAttributes.Normal;
        if (ProfileDirectory.Exists(path)) return FileAttributes.Directory;
        throw Missing(path);
    }

    /// <summary>Reads one complete item.</summary>
    public static byte[] ReadAllBytes(string path)
        => ProfileDocuments.For(path) is { } documents
            ? documents.Get(path)?.Content ?? throw Missing(path) : File.ReadAllBytes(path);

    /// <summary>Reads one complete item.</summary>
    public static Task<byte[]> ReadAllBytesAsync(string path, CancellationToken cancellationToken = default)
        => IsRemote(path) ? Task.Run(() => ReadAllBytes(path), cancellationToken) : File.ReadAllBytesAsync(path, cancellationToken);

    /// <summary>Reads text, recognizing a byte order mark.</summary>
    public static string ReadAllText(string path, Encoding? encoding = null)
    {
        if (!IsRemote(path)) return File.ReadAllText(path, encoding ?? Utf8);
        using var reader = new StreamReader(Open(path, FileMode.Open, FileAccess.Read), encoding ?? Utf8, true);
        return reader.ReadToEnd();
    }

    /// <summary>Reads text as UTF-8 unless a byte order mark says otherwise.</summary>
    public static Task<string> ReadAllTextAsync(string path, CancellationToken cancellationToken = default)
        => ReadAllTextAsync(path, Utf8, cancellationToken);

    /// <summary>Reads text with the supplied encoding.</summary>
    public static Task<string> ReadAllTextAsync(string path, Encoding encoding, CancellationToken cancellationToken = default)
        => IsRemote(path) ? Task.Run(() => ReadAllText(path, encoding), cancellationToken) : File.ReadAllTextAsync(path, encoding, cancellationToken);

    /// <summary>Reads lines from one version of an item.</summary>
    public static IEnumerable<string> ReadLines(string path, Encoding? encoding = null)
    {
        using var reader = new StreamReader(Open(path, FileMode.Open, FileAccess.Read), encoding ?? Utf8, true);
        while (reader.ReadLine() is { } line) yield return line;
    }

    /// <summary>Reads lines from one version of an item.</summary>
    public static Task<string[]> ReadAllLinesAsync(string path, Encoding encoding, CancellationToken cancellationToken = default)
        => IsRemote(path) ? Task.Run(() => ReadLines(path, encoding).ToArray(), cancellationToken) : File.ReadAllLinesAsync(path, encoding, cancellationToken);

    /// <summary>Replaces one item.</summary>
    public static void WriteAllBytes(string path, ReadOnlySpan<byte> bytes)
    {
        if (ProfileDocuments.For(path) is { } documents) documents.Commit([new(path, bytes.ToArray())]);
        else File.WriteAllBytes(path, bytes);
    }

    /// <summary>Replaces one item.</summary>
    public static Task WriteAllBytesAsync(string path, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default)
        => IsRemote(path) ? Task.Run(() => WriteAllBytes(path, bytes.Span), cancellationToken) : File.WriteAllBytesAsync(path, bytes, cancellationToken);

    /// <summary>Replaces text with the specified encoding or UTF-8 without a BOM.</summary>
    public static void WriteAllText(string path, string? contents, Encoding? encoding = null)
    {
        if (!IsRemote(path)) { File.WriteAllText(path, contents, encoding ?? Utf8); return; }
        encoding ??= Utf8;
        WriteAllBytes(path, [.. encoding.GetPreamble(), .. encoding.GetBytes(contents ?? "")]);
    }

    /// <summary>Replaces one item with UTF-8 text.</summary>
    public static Task WriteAllTextAsync(string path, string? contents, CancellationToken cancellationToken = default)
        => WriteAllTextAsync(path, contents, Utf8, cancellationToken);

    /// <summary>Replaces one item with the supplied text.</summary>
    public static Task WriteAllTextAsync(string path, string? contents, Encoding encoding, CancellationToken cancellationToken = default)
        => IsRemote(path) ? Task.Run(() => WriteAllText(path, contents, encoding), cancellationToken) : File.WriteAllTextAsync(path, contents, encoding, cancellationToken);

    /// <summary>Appends text using a conditional write on the previous version.</summary>
    public static void AppendAllText(string path, string? contents, Encoding? encoding = null)
    {
        using var writer = new StreamWriter(Open(path, FileMode.Append, FileAccess.Write), encoding ?? Utf8);
        writer.Write(contents);
    }

    /// <summary>Creates an item atomically and returns false if one already exists.</summary>
    public static bool TryCreate(string path, byte[] bytes)
    {
        if (ProfileDocuments.For(path) is { } documents)
        {
            try { documents.Commit([new(path, bytes, "")]); }
            catch (ProfileConflictException) { return false; }
        }
        else
        {
            FileStream stream;
            try { stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write); }
            catch (IOException) when (File.Exists(path)) { return false; }
            using (stream) stream.Write(bytes);
        }
        return true;
    }

    /// <summary>Deletes only the version inspected by a retention operation.</summary>
    public static bool TryDelete(string path, ProfileFileInfo expected)
    {
        if (ProfileDocuments.For(path) is { } documents)
        {
            try { documents.Commit([new(path, null, expected.Version)]); }
            catch (ProfileConflictException) { return false; }
        }
        else
        {
            if (Stat(path) != expected) return false;
            File.Delete(path);
        }
        return true;
    }

    /// <summary>Deletes an item if present.</summary>
    public static void Delete(string path)
    {
        if (ProfileDocuments.For(path) is { } documents) documents.Commit([new(path, null)]);
        else File.Delete(path);
    }

    /// <summary>Copies an item, including explicit imports and exports.</summary>
    public static void Copy(string source, string destination, bool overwrite = false)
    {
        if (ProfileDocuments.For(destination) is { } target)
            target.Commit([new(destination, ReadAllBytes(source), overwrite ? null : "")]);
        else if (IsRemote(source))
        {
            var bytes = ReadAllBytes(source);
            using var stream = new FileStream(destination, overwrite ? FileMode.Create : FileMode.CreateNew, FileAccess.Write);
            stream.Write(bytes);
        }
        else File.Copy(source, destination, overwrite);
    }

    /// <summary>Moves an item in a single transaction within a store.</summary>
    public static void Move(string source, string destination, bool overwrite = false)
    {
        var documents = ProfileDocuments.For(source);
        var target = ProfileDocuments.For(destination);
        if (documents is null && target is null) { File.Move(source, destination, overwrite); return; }
        if (documents is null || documents != target)
            throw new IOException("An atomic move cannot cross storage providers.");
        var item = documents.Get(source) ?? throw Missing(source);
        if (Path.GetFullPath(source).Equals(Path.GetFullPath(destination), ProfileDocuments.Comparison)) return;
        documents.Commit([new(destination, item.Content, overwrite ? null : "", ModifiedUtc: item.ModifiedUtc), new(source, null, item.Version)]);
    }

    /// <summary>Opens a seekable item stream. A write is persisted at flush or close.</summary>
    public static Stream Open(string path, FileMode mode, FileAccess access, FileShare share = FileShare.Read,
        int bufferSize = 4096, FileOptions options = FileOptions.None)
    {
        if (ProfileDocuments.For(path) is not { } documents) return new FileStream(path, mode, access, share, bufferSize, options);
        var item = documents.Get(path);
        if (item is null && mode is FileMode.Open or FileMode.Truncate) throw Missing(path);
        if (item is not null && mode == FileMode.CreateNew) throw new ProfileConflictException();
        if (access == FileAccess.Read) return new MemoryStream(item?.Content ?? [], writable: false);
        return new DocumentStream(documents, path, item, mode);
    }

    /// <summary>Waits for the bytes to reach the storage provider.</summary>
    public static void FlushToDisk(Stream stream)
    {
        if (stream is FileStream file) file.Flush(flushToDisk: true);
        else stream.Flush();
    }

    private static FileNotFoundException Missing(string path) => new("Profile item not found.", path);

    private sealed class DocumentStream : MemoryStream
    {
        private readonly IProfileDocuments _documents;
        private readonly string _path;
        private string _version;
        private byte[]? _original;
        private bool _closed;

        internal DocumentStream(IProfileDocuments documents, string path, ProfileDocument? item, FileMode mode)
        {
            _documents = documents;
            _path = path;
            _version = item?.Version ?? "";
            _original = item?.Content;
            if (item is not null && mode is not (FileMode.Create or FileMode.Truncate)) Write(item.Content);
            if (mode != FileMode.Append) Position = 0;
        }

        public override void Flush()
        {
            if (_closed) return;
            var bytes = GetBuffer().AsSpan(0, checked((int)Length));
            if (_original is not null && bytes.SequenceEqual(_original)) return;
            var content = bytes.ToArray();
            // An acknowledged conflict or an uncertain network failure must not be retried by Dispose.
            _closed = true;
            _version = _documents.Commit([new(_path, content, _version)])[0]!;
            _original = content;
            _closed = false;
        }

        public override Task FlushAsync(CancellationToken cancellationToken)
            => Task.Run(Flush, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            try { if (disposing) Flush(); }
            finally
            {
                _closed = true;
                base.Dispose(disposing);
            }
        }
    }
}
