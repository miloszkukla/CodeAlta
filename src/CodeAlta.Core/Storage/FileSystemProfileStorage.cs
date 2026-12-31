namespace CodeAlta.Core.Storage;

/// <summary>
/// The working files themselves are durable. The owning stores publish every change directly, including
/// the stores that open a read-only profile. Opening one must never create a folder or take a writer lock.
/// </summary>
public sealed class FileSystemProfileStorage : IProfileStorage
{
    /// <inheritdoc/>
    public IProfileStorageSession Open(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        return new Session();
    }

    private sealed class Session : IProfileStorageSession
    {
        public IProfileDocuments? Documents => null;
        public void Dispose() { }
    }
}
