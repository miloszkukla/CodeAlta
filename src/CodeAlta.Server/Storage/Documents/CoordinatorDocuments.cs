using System.Text.Json;
using CodeAlta.Core.Storage;

namespace CodeAlta.Server.Storage.Documents;

// The head is a serialization point, not a catalog of records. A single conditional commit changes
// it alongside every mutation. Checking it around multiple reads gives a consistent snapshot.
internal sealed record CoordinatorHead(int Format, Guid Revision, long AuditSequence = 0, string AuditHash = "", string? OrganizationId = null);

internal sealed class CoordinatorDocuments(IProfileDocuments store, string root, string? legacyPath = null)
{
    internal const int Format = 1;
    internal IProfileDocuments Store => store;
    internal string Root => root;
    internal string HeadPath => Path.Combine(root, "head.json");
    internal bool Exists
    {
        get
        {
            if (store.Stat(HeadPath) is not null) return true;
            return CheckEmpty() is not null;
        }
    }

    // A concurrent first start can create the head between the initial read and the orphan check.
    private ProfileDocument? CheckEmpty()
    {
        if (store.ListMetadata(root + Path.DirectorySeparatorChar).Count != 0
            || legacyPath is not null && ProfileDocuments.For(legacyPath)?.Stat(Path.Combine(legacyPath, "schema.json")) is not null)
            return store.Get(HeadPath) ?? throw new InvalidDataException("Coordinator data exists without a supported head. Restore a backup before starting.");
        return null;
    }

    internal static CoordinatorDocuments? For(string databasePath)
    {
        var folder = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(databasePath))!, "coordinator");
        return ProfileDocuments.For(folder) is { } documents ? new CoordinatorDocuments(documents, folder, databasePath) : null;
    }

    internal static byte[] Serialize(CoordinatorHead head)
        => JsonSerializer.SerializeToUtf8Bytes(head, CoordinatorJson.Default.CoordinatorHead);

    internal static CoordinatorHead ReadHead(ProfileDocument doc)
    {
        try
        {
            var head = JsonSerializer.Deserialize(doc.Content, CoordinatorJson.Default.CoordinatorHead);
            return head is { Format: Format, AuditSequence: >= 0, AuditHash: not null } && head.Revision != Guid.Empty
                && (head.AuditSequence == 0) == (head.AuditHash.Length == 0)
                ? head : throw new InvalidDataException("Unknown coordinator document format.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Malformed coordinator head.", exception);
        }
    }

    internal void Initialize(bool readOnly)
    {
        if ((store.Get(HeadPath) ?? CheckEmpty()) is { } current)
        {
            ReadHead(current);
            return;
        }

        if (readOnly) throw new FileNotFoundException("The coordinator does not exist.", root);
        try
        {
            store.Commit([new(HeadPath, Serialize(new(Format, Guid.NewGuid())), "", Json: true)]);
        }
        catch (ProfileConflictException) when (Exists)
        {
            ReadHead(store.Get(HeadPath)!);
        }
    }

    private IReadOnlyList<ProfileDocument> Snapshot()
    {
        var head = store.Get(HeadPath) ?? throw new FileNotFoundException("Missing coordinator or backup.", root);
        ReadHead(head);
        var snapshot = store.List(root + Path.DirectorySeparatorChar);
        if (store.Stat(HeadPath)?.Version != head.Version) throw new ProfileConflictException();
        return snapshot;
    }

    private CoordinatorDocuments Backup(string path)
    {
        var folder = Path.GetFullPath(path);
        var directory = Path.Combine(Path.GetDirectoryName(root)!, "backups");
        if (!ReferenceEquals(ProfileDocuments.For(folder), store) || Path.GetDirectoryName(folder) != directory)
            throw new IOException("Choose a backup name in the server's backups directory.");
        return new CoordinatorDocuments(store, folder);
    }

    internal void CopyTo(string destination)
    {
        var copy = Backup(destination);
        if (copy.Exists) throw new IOException("This backup already exists.");
        Copy(Snapshot(), root, copy.Root, []);
    }

    internal void RestoreFrom(string source)
    {
        var copy = Backup(source);
        Copy(copy.Snapshot(), copy.Root, root, Exists ? Snapshot() : []);
    }

    private void Copy(IReadOnlyList<ProfileDocument> source, string from, string to, IReadOnlyList<ProfileDocument> existing)
    {
        var replaced = existing.ToDictionary(d => d.Path, StringComparer.Ordinal);
        var changes = new List<ProfileChange>();
        foreach (var item in source)
        {
            var key = Path.Combine(to, Path.GetRelativePath(from, item.Path));
            replaced.Remove(key, out var previous);
            changes.Add(new(key, item.Content, previous?.Version ?? "", Json: true));
        }
        changes.AddRange(replaced.Values.Select(d => new ProfileChange(d.Path, null, d.Version)));
        store.Commit(changes);
    }

    internal IEnumerable<string> Copies(string directory)
        => store.ListMetadata(directory + Path.DirectorySeparatorChar)
            .Where(item => Path.GetFileName(item.Path) == "head.json" && Path.GetDirectoryName(Path.GetDirectoryName(item.Path)) == directory)
            .OrderByDescending(item => item.LastWriteTimeUtc)
            .Select(item => Path.GetDirectoryName(item.Path)!);

    internal void DeleteCopy(string backup)
        => store.Commit(Backup(backup).Snapshot().Select(d => new ProfileChange(d.Path, null, d.Version)).ToArray());
}
