namespace CodeAlta.Core.Storage;

/// <summary>
/// Provides the durable storage of a profile. Its stores use one working directory so that journal readers,
/// editors, native tools and SQLite all see the same files. Open it before creating any of those stores.
/// </summary>
public interface IProfileStorage
{
    /// <summary>Prepares the working directory for a host. Keep the session open until the last writer has closed.</summary>
    /// <param name="root">The profile directory, including the state directories of its instances.</param>
    /// <exception cref="ArgumentException">The root is empty or invalid.</exception>
    /// <exception cref="IOException">The profile could not be opened safely.</exception>
    IProfileStorageSession Open(string root);
}

/// <summary>A host's access to a profile. Disposal flushes pending changes and releases the provider.</summary>
public interface IProfileStorageSession : IDisposable
{
    /// <summary>Commits pending changes to durable storage.</summary>
    /// <exception cref="IOException">The provider could not commit the changes.</exception>
    void Flush();
}
