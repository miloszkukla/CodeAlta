using CodeAlta.Core.Storage;
using CodeAlta.Storage;

namespace CodeAlta.Hosting;

/// <summary>Opens the shared profile for Desktop, TUI, CLI and Node before the first settings read.</summary>
public static class ProfileStorage
{
    /// <summary>Opens the selected profile storage, using the file system by default.</summary>
    /// <param name="root">The global profile directory.</param>
    /// <param name="getVariable">The host's environment reader. Defaults to the process environment.</param>
    /// <exception cref="ArgumentException">The root is empty or invalid.</exception>
    /// <exception cref="IOException">The configured provider is unknown or failed to open the profile.</exception>
    public static IProfileStorageSession Open(string root, Func<string, string?>? getVariable = null)
        => ProfileStorageProvider.Select(getVariable ?? Environment.GetEnvironmentVariable, server: false).Open(root);
}
