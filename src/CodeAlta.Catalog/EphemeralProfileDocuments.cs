using CodeAlta.Core.Storage;

namespace CodeAlta.Catalog;

// The CLI owns a private, disposable index and never mutates the running host’s index.
internal sealed class EphemeralProfileDocuments : IProfileDocuments
{
    private readonly Dictionary<string, ProfileDocument> _documents = new(StringComparer.Ordinal);

    private static ProfileDocument Copy(ProfileDocument item) => item with { Content = item.Content.ToArray() };

    public ProfileDocument? Get(string path)
    {
        lock (_documents) return _documents.TryGetValue(path, out var item) ? Copy(item) : null;
    }

    public IReadOnlyList<ProfileDocument> List(string prefix)
    {
        lock (_documents)
            return _documents.Values.Where(d => d.Path.StartsWith(prefix, StringComparison.Ordinal)).Select(Copy).ToArray();
    }

    public IReadOnlyList<string?> Commit(IReadOnlyList<ProfileChange> changes)
    {
        lock (_documents)
        {
            foreach (var change in changes)
                if (change.ExpectedVersion is { } expected && expected != (Get(change.Path)?.Version ?? ""))
                    throw new ProfileConflictException();

            var versions = new List<string?>();
            foreach (var change in changes)
            {
                if (change.Content is null)
                {
                    _documents.Remove(change.Path);
                    versions.Add(null);
                }
                else
                {
                    var version = Guid.NewGuid().ToString("N");
                    _documents[change.Path] = new(change.Path, change.Content.ToArray(), version, change.ModifiedUtc ?? DateTime.UtcNow);
                    versions.Add(version);
                }
            }
            return versions;
        }
    }
}
