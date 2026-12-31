using CodeAlta.Agent;
using CodeAlta.Catalog;

namespace CodeAlta.Desktop;

/// <summary>
/// Picks a starting provider from the enabled providers of a space. The project's <c>[chat].default_provider</c>
/// takes precedence over the user's setting. Settings, new sessions, work items and automations share the fallback.
/// </summary>
internal sealed class DesktopDefaultProvider
{
    private readonly CatalogOptions _options;
    private readonly Lock _gate = new();
    private (DateTime Written, long Length, string? Key)? _global;
    private readonly CachedSpaceAssignments _assignments;

    internal DesktopDefaultProvider(CatalogOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _assignments = new CachedSpaceAssignments(new CodeAltaConfigStore(options));
    }

    /// <summary>Gets the default provider the configuration names, whether or not it is enabled; null when it names none or cannot be read.</summary>
    /// <param name="projectPath">The folder of a project, whose configuration comes first; null for the user's configuration alone.</param>
    internal string? Configured(string? projectPath = null)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(projectPath)) return new CodeAltaConfigStore(_options).GetEffectiveDefaultProvider(projectPath);

            // The page asks often: the user's file is read again only when it changed.
            var file = new FileInfo(_options.ConfigPath);
            var stamp = file.Exists ? (file.LastWriteTimeUtc, file.Length) : (default, -1L);
            lock (_gate)
            {
                if (_global is { } known && (known.Written, known.Length) == stamp) return known.Key;
            }

            var key = new CodeAltaConfigStore(_options).GetEffectiveDefaultProvider();
            lock (_gate)
            {
                _global = (stamp.Item1, stamp.Item2, key);
            }

            return key;
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Use the fallback when the configuration cannot be read.
            return null;
        }
    }

    /// <summary>Gets the provider a new session starts with among the enabled ones; null when none is enabled.</summary>
    /// <param name="enabled">The enabled providers, in the order they are listed.</param>
    /// <param name="projectPath">The folder of the project of the session; null for a session of no project.</param>
    internal ModelProviderDescriptor? Of(IReadOnlyList<ModelProviderDescriptor> enabled, string? projectPath = null)
        => Pick(enabled, Configured(projectPath));

    /// <summary>
    /// Gets the provider a new session of a space starts with among the enabled providers of that space; null when
    /// none of them is.
    /// </summary>
    /// <param name="enabled">The enabled providers, in the order they are listed.</param>
    /// <param name="projectPath">The folder of the project of the session; null for a session of no project.</param>
    /// <param name="spaceId">The space of the session; null for the default space.</param>
    internal ModelProviderDescriptor? Of(IReadOnlyList<ModelProviderDescriptor> enabled, string? projectPath, string? spaceId)
        => Pick(InSpace(enabled, spaceId), Configured(projectPath));

    /// <summary>Keeps the providers available in a space, in their order.</summary>
    /// <param name="providers">The providers.</param>
    /// <param name="spaceId">The space; null for the default space.</param>
    internal IReadOnlyList<ModelProviderDescriptor> InSpace(IReadOnlyList<ModelProviderDescriptor> providers, string? spaceId)
    {
        ArgumentNullException.ThrowIfNull(providers);
        var assignments = Assignments();
        return [.. providers.Where(provider => assignments.IsAvailable(SpaceResourceKind.Provider, provider.ProviderId.Value, spaceId))];
    }

    /// <summary>Tells whether a provider is available in a space.</summary>
    /// <param name="providerKey">The key of the provider.</param>
    /// <param name="spaceId">The space; null for the default space.</param>
    internal bool IsInSpace(string providerKey, string? spaceId)
        => string.IsNullOrWhiteSpace(providerKey) || Assignments().IsAvailable(SpaceResourceKind.Provider, providerKey, spaceId);

    /// <summary>
    /// Gets the spaces each provider is assigned to in the user's configuration, read again when the file changes; a
    /// configuration that cannot be read keeps the assignments it gave last, or none.
    /// </summary>
    internal SpaceAssignments Assignments() => _assignments.Current();

    /// <summary>
    /// Gets the configured provider when enabled. Lists with native Codex fall back to display order
    /// since an instance can move between built-in and plugin without changing its name.
    /// Other lists keep their existing preference for providers marked as defaults.
    /// </summary>
    internal static ModelProviderDescriptor? Pick(IReadOnlyList<ModelProviderDescriptor> enabled, string? configured)
    {
        ArgumentNullException.ThrowIfNull(enabled);
        return Pick(enabled, configured, static provider => provider.ProviderId.Value,
            static provider => provider is { ProviderType: "codex-cli", NativeSessionProtocol: "codex-app-server" },
            static provider => provider.IsDefault);
    }

    internal static T? Pick<T>(IReadOnlyList<T> enabled, string? configured, Func<T, string> key,
        Func<T, bool> isNativeCodex, Func<T, bool> isDefault)
        where T : class
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var requested = configured.Trim();
            if (enabled.FirstOrDefault(provider => string.Equals(key(provider), requested, StringComparison.OrdinalIgnoreCase)) is { } selected)
                return selected;
        }

        if (!enabled.Any(isNativeCodex) && enabled.FirstOrDefault(isDefault) is { } fallback)
            return fallback;

        return enabled.FirstOrDefault();
    }
}
