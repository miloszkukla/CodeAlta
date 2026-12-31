using CodeAlta.Core.Storage;

namespace CodeAlta.Testing;

internal sealed class InMemoryProfileDocuments : IProfileDocuments
{
    private readonly Dictionary<string, ProfileDocument> _documents = new(StringComparer.Ordinal);

    public ProfileDocument? Get(string path)
    {
        lock (_documents) return _documents.GetValueOrDefault(path);
    }

    public IReadOnlyList<ProfileDocument> List(string prefix)
    {
        lock (_documents)
            return _documents.Values.Where(d => d.Path.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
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
                    _documents[change.Path] = new(change.Path, change.Content, version, change.ModifiedUtc ?? DateTime.UtcNow);
                    versions.Add(version);
                }
            }
            return versions;
        }
    }
}
