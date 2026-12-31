namespace CodeAlta.Core.Storage;

/// <summary>
/// Placement of directories that native programs open by name. A provider can assign a mounted
/// volume independently of its document namespace. User-selected checkouts and browsers keep their paths.
/// </summary>
public interface INativeProfileStorage
{
    /// <summary>Private paths outside the profile that browser and sandbox policies must also protect.</summary>
    IReadOnlyList<string> PrivatePaths => [];

    /// <summary>Returns the physical directory for CodeAlta-managed Git worktrees.</summary>
    string WorktreesRoot(string globalRoot);

    /// <summary>Returns the private physical directory passed to native browser processes.</summary>
    string BrowserProfilesRoot(string stateRoot);

    /// <summary>The logical document directory for verified installer packages, if enabled.</summary>
    string? PackageRoot { get; }
}
