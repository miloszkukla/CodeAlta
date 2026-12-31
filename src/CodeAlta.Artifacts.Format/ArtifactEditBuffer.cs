using CodeAlta.Core.Storage;

namespace CodeAlta.Artifacts;

// The callback API of ArtifactFolderChange edits a separate tree. Keep that tree in memory for
// document stores and publish the completed edits in one transaction. An exception or cancellation
// simply discards the buffer. No staging files or recovery markers are needed in the profile.
internal sealed class ArtifactEditBuffer : IProfileDocuments
{
    private static readonly StringComparer Names = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly StringComparison Comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private readonly Dictionary<string, ProfileDocument> _items = new(Names);

    internal static async ValueTask ReplaceAsync(
        IProfileDocuments documents, string target, bool copy,
        Func<string, CancellationToken, ValueTask> edit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var prefix = target + Path.DirectorySeparatorChar;
        var original = documents.List(prefix).ToDictionary(item => item.Path, Names);
        if (original.Count == 0) throw new DirectoryNotFoundException($"The artifact folder '{target}' does not exist.");

        var buffer = new ArtifactEditBuffer();
        var root = target + ".changing-" + Guid.NewGuid().ToString("N");
        using var registered = ProfileDocuments.Register(root, buffer);
        var working = Path.Combine(root, "content");
        var workingPrefix = working + Path.DirectorySeparatorChar;
        if (copy)
        {
            foreach (var item in original.Values)
            {
                var path = workingPrefix + item.Path[prefix.Length..];
                buffer._items.Add(path, item with { Path = path });
            }
        }

        await edit(working, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var edited = buffer.List(workingPrefix);
        if (edited.Count == 0) throw new InvalidOperationException("The new folder of the artifact was not created.");

        var changes = new List<ProfileChange>();
        foreach (var item in edited)
        {
            var path = prefix + item.Path[workingPrefix.Length..];
            if (original.Remove(path, out var previous) && previous.Version == item.Version) continue;
            changes.Add(new(path, item.Content, previous?.Version ?? "", ModifiedUtc: item.ModifiedUtc));
        }

        foreach (var old in original.Values) changes.Add(new(old.Path, null, old.Version));
        if (changes.Count > 0) documents.Commit(changes);
    }

    public ProfileDocument? Get(string path)
    {
        lock (_items) return _items.GetValueOrDefault(path);
    }

    public IReadOnlyList<ProfileDocument> List(string prefix)
    {
        lock (_items) return _items.Values.Where(item => item.Path.StartsWith(prefix, Comparison)).ToArray();
    }

    public IReadOnlyList<string?> Commit(IReadOnlyList<ProfileChange> changes)
    {
        lock (_items)
        {
            foreach (var change in changes)
            {
                if (change.ExpectedVersion is { } expected && expected != (_items.GetValueOrDefault(change.Path)?.Version ?? ""))
                    throw new ProfileConflictException();
            }

            var versions = new string?[changes.Count];
            for (var index = 0; index < changes.Count; index++)
            {
                var change = changes[index];
                if (change.Content is null)
                {
                    _items.Remove(change.Path);
                    continue;
                }

                var version = Guid.NewGuid().ToString("N");
                _items[change.Path] = new(change.Path, change.Content, version, change.ModifiedUtc ?? DateTime.UtcNow);
                versions[index] = version;
            }

            return versions;
        }
    }
}
