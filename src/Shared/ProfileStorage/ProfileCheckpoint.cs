using System.Buffers;
using System.Security.Cryptography;

namespace CodeAlta.Storage;

/// <summary>
/// A committed manifest names exactly the blocks that exist for the profile. Identical blocks, including
/// the unchanged prefix of an appended journal, are shared. Never delete a block another file still uses.
/// </summary>
internal sealed class ProfileCheckpoint(ProfileFiles files, RavenDbDocuments documents, string work)
{
    internal Manifest? Commit(Manifest? previous, Action<Guid> beforeSend)
    {
        var existing = previous?.Files.ToDictionary(file => file.Path, StringComparer.Ordinal) ?? [];
        var oldBlocks = existing.Values.SelectMany(file => file.Blocks).ToHashSet(StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.Ordinal);
        var next = new Manifest(1, Guid.NewGuid(), []);
        var changed = previous is null;

        // A first import may contain many large binaries. Spool only the changes, never the whole batch in RAM.
        using var body = new FileStream(Path.Combine(work, Path.GetRandomFileName()), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.DeleteOnClose);
        var added = new List<(string Hash, int Length)>();
        var buffer = ArrayPool<byte>.Shared.Rent(RavenDbDocuments.BlockSize);
        try
        {
            foreach (var file in files.Enumerate(requireRoot: existing.Count > 0))
            {
                var path = files.GetRelativePath(file);
                existing.Remove(path, out var old);
                var database = files.IsDatabase(path);
                var ticks = file.LastWriteTimeUtc.Ticks;
                var executable = !OperatingSystem.IsWindows() && (file.UnixFileMode & UnixFileMode.UserExecute) != 0;
                // Only skip stable append-only journals. A manual edit elsewhere may preserve size and mtime.
                if (path.EndsWith(".jsonl", StringComparison.Ordinal) && old is not null && old.Length == file.Length && old.ModifiedUtcTicks == ticks && old.Executable == executable)
                {
                    next.Files.Add(old);
                    used.UnionWith(old.Blocks);
                    continue;
                }

                var snapshot = database ? Path.Combine(work, Path.GetRandomFileName()) : null;
                try
                {
                    if (snapshot is not null) ProfileFiles.SnapshotDatabase(file, snapshot);
                    using var input = new FileStream(snapshot ?? file.FullName, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
                    var length = input.Length;
                    var blocks = new List<string>();
                    for (long offset = 0; offset < length; offset += RavenDbDocuments.BlockSize)
                    {
                        var block = buffer.AsSpan(0, (int)Math.Min(RavenDbDocuments.BlockSize, length - offset));
                        input.ReadExactly(block);
                        var hash = Convert.ToHexString(SHA256.HashData(block));
                        blocks.Add(hash);
                        if (used.Add(hash) && !oldBlocks.Contains(hash))
                        {
                            body.Write(block);
                            added.Add((hash, block.Length));
                        }
                    }

                    // A concurrently replaced file must be retried, not published under another version's stamp.
                    file.Refresh();
                    if (!database && (!file.Exists || file.Length != length || file.LastWriteTimeUtc.Ticks != ticks))
                        throw new IOException();
                    if (old is not null && old.Blocks.SequenceEqual(blocks) && old.Executable == executable
                        && (database || old.ModifiedUtcTicks == ticks))
                        next.Files.Add(old);
                    else
                    {
                        next.Files.Add(new StoredFile(path, length, ticks, executable, [.. blocks]));
                        changed = true;
                    }
                }
                finally
                {
                    if (snapshot is not null) File.Delete(snapshot);
                }
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }

        if (!changed && existing.Count == 0) return null;
        // Skipping a directory that became a link or checkout must not silently erase its previous contents.
        foreach (var removed in existing.Keys)
        {
            if (Path.Exists(files.GetLocalPath(removed))) throw ProfileStorageFailure.Conflict();
        }
        beforeSend(next.Revision);
        oldBlocks.ExceptWith(used);
        documents.Commit(body, added, next, oldBlocks);
        return next;
    }

    internal void Restore(Manifest manifest)
    {
        // Validate and stage the entire profile before exposing any of it to the host. Never overwrite local edits.
        var targets = new HashSet<string>(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        foreach (var file in manifest.Files)
        {
            var target = files.GetLocalPath(file.Path);
            if (!targets.Add(target) || Path.Exists(target) || file.Length < 0
                || file.Blocks.Length != (file.Length == 0 ? 0 : (file.Length - 1) / RavenDbDocuments.BlockSize + 1)
                || file.Blocks.Any(hash => hash.Length != 64 || !hash.All(char.IsAsciiHexDigitUpper)))
                throw new InvalidDataException();
            if (files.IsDatabase(file.Path) && (Path.Exists(target + "-wal") || Path.Exists(target + "-shm") || Path.Exists(target + "-journal")))
                throw ProfileStorageFailure.Conflict();
        }

        foreach (var target in targets)
        {
            for (var parent = Path.GetDirectoryName(target); parent is not null; parent = Path.GetDirectoryName(parent))
                if (targets.Contains(parent) || File.Exists(parent)) throw new InvalidDataException();
        }

        var staged = new List<(string Source, string Path)>();
        try
        {
            foreach (var file in manifest.Files)
            {
                var source = Path.Combine(work, Path.GetRandomFileName());
                using (var output = new FileStream(source, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    staged.Add((source, file.Path));
                    documents.ReadBlocks(file, output);
                }
                File.SetLastWriteTimeUtc(source, new DateTime(file.ModifiedUtcTicks, DateTimeKind.Utc));
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(source, UnixFileMode.UserRead | UnixFileMode.UserWrite | (file.Executable ? UnixFileMode.UserExecute : 0));
            }

            foreach (var (source, path) in staged)
            {
                var target = files.GetLocalPath(path);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                // The application database may refer to another working directory or a slightly older
                // journal generation. Its owner rebuilds the derived list without touching plugin data.
                if (files.IsDatabase(path) && path.EndsWith("/alta.sqlite3", StringComparison.Ordinal))
                {
                    ProfileFiles.CheckLinks(target + ".restored");
                    using var marker = File.Open(target + ".restored", FileMode.OpenOrCreate, FileAccess.Write);
                }
                File.Move(source, target);
            }
        }
        finally
        {
            foreach (var (source, _) in staged) File.Delete(source);
        }
    }
}
