namespace CodeAlta.Core.Storage;

/// <summary>Chooses where a host reads and writes its durable state, before the first settings read.</summary>
public interface IProfileStorage
{
    /// <summary>Opens the profile's namespace. Keep the session open until the last writer has closed.</summary>
    /// <param name="root">The logical profile root, including the state directories of its instances.</param>
    IProfileStorageSession Open(string root);
}

/// <summary>Owns the provider's registration and connections. Writes commit at the operation boundary.</summary>
public interface IProfileStorageSession : IDisposable
{
    /// <summary>The primary document provider, or null when the host uses the native file system.</summary>
    IProfileDocuments? Documents { get; }
}
