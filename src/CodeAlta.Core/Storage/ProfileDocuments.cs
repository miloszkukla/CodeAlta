namespace CodeAlta.Core.Storage;

/// <summary>
/// Associates the logical names used by existing stores with their document provider for the lifetime
/// of the host. A process can run several profiles. Names outside a registered namespace stay on disk.
/// </summary>
public static class ProfileDocuments
{
    private static readonly object Gate = new();
    private static volatile Registration[] _registrations = [];
    internal static readonly StringComparison Comparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// Registers a root. The optional selector receives a slash-separated name relative to the root.
    /// The most specific root owns a name. Dispose the registration after the host closes all stores.
    /// </summary>
    public static IDisposable Register(string root, IProfileDocuments documents, Func<string, bool>? includes = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentNullException.ThrowIfNull(documents);
        var registration = new Registration(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), documents, includes);
        lock (Gate)
        {
            if (_registrations.Any(r => r.Root.Equals(registration.Root, Comparison)))
                throw new IOException("A document store is already open for this profile directory.");
            _registrations = _registrations.Append(registration).OrderByDescending(r => r.Root.Length).ToArray();
        }
        return registration;
    }

    /// <summary>Returns the active document provider for a logical name, or null for a physical file.</summary>
    public static IProfileDocuments? For(string path) => Lookup(path)?.Documents;

    /// <summary>Returns the registered root of a managed logical name, or null for a physical file.</summary>
    public static string? RegisteredRoot(string path) => Lookup(path)?.Root;

    /// <summary>
    /// Gets the native resource provider for a profile, including execution paths intentionally
    /// outside the document selector. This never grants document access to the named path.
    /// </summary>
    public static INativeProfileStorage? NativeFor(string path) => Lookup(path, native: true)?.Documents as INativeProfileStorage;

    private static Registration? Lookup(string path, bool native = false)
    {
        var registrations = _registrations;
        if (registrations.Length == 0 || string.IsNullOrEmpty(path)) return null;
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        foreach (var registration in registrations)
        {
            if (full.Equals(registration.Root, Comparison)) return registration;
            if (!full.StartsWith(registration.Prefix, Comparison)) continue;
            return native || registration.Includes is null || registration.Includes(full[registration.Prefix.Length..].Replace(Path.DirectorySeparatorChar, '/'))
                ? registration : null;
        }
        return null;
    }

    internal static string PrefixOf(string path)
    {
        var full = Path.GetFullPath(path);
        return Path.EndsInDirectorySeparator(full) ? full : full + Path.DirectorySeparatorChar;
    }

    private sealed record Registration(string Root, IProfileDocuments Documents, Func<string, bool>? Includes) : IDisposable
    {
        internal readonly string Prefix = PrefixOf(Root);

        public void Dispose()
        {
            lock (Gate)
                _registrations = _registrations.Where(r => !ReferenceEquals(this, r)).ToArray();
        }
    }
}
