using CodeAlta.Core.Storage;

namespace CodeAlta.Plugins;

// Keep plugins inside their own logical namespace, including the read side of multi-gets and prefix scans.
internal sealed class PluginDocuments(IProfileDocuments store, string root, CancellationToken lifetime) : IProfileDocuments
{
    private readonly string _prefix = root + Path.DirectorySeparatorChar;

    private string Check(string path)
    {
        lifetime.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(path) || !path.StartsWith(_prefix, StringComparison.Ordinal)
            || !string.Equals(path, Path.GetFullPath(path), StringComparison.Ordinal))
            throw new ArgumentException("The document is outside the plugin's namespace.", nameof(path));
        return path;
    }

    public ProfileDocument? Get(string path) => store.Get(Check(path));
    public ProfileFileInfo? Stat(string path) => store.Stat(Check(path));
    public IReadOnlyList<ProfileDocument?> GetMany(IReadOnlyList<string> paths) => store.GetMany(paths.Select(Check).ToArray());
    public IReadOnlyList<ProfileDocument> List(string prefix) => store.List(Check(prefix));
    public IReadOnlyList<ProfileFileInfo> ListMetadata(string prefix) => store.ListMetadata(Check(prefix));
    public IReadOnlyList<ProfileDocument> Query(string prefix, params ProfileFilter[] filters) => store.Query(Check(prefix), filters);

    public IReadOnlyList<string?> Commit(IReadOnlyList<ProfileChange> changes)
    {
        foreach (var change in changes) Check(change.Path);
        return store.Commit(changes);
    }
}
