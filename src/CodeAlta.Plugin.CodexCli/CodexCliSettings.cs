using System.Text.RegularExpressions;
using CodeAlta.CodexAppServer;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.CodexCli;

/// <summary>The settings of a Codex CLI provider, as its section of the configuration gives them.</summary>
/// <param name="Command">The <c>codex</c> or <c>codex-app-server</c> the user named, or <see langword="null"/> for the pinned package.</param>
/// <param name="ConfiguredHome">The <c>CODEX_HOME</c> the user named, or <see langword="null"/> for the default one.</param>
/// <param name="Environment">Variables set for the app-server.</param>
internal sealed record CodexCliSettings(string? Command, string? ConfiguredHome, IReadOnlyDictionary<string, string> Environment)
{
    /// <summary>Use the Codex profile and native session features without writing managed configuration.</summary>
    public bool NativeMode { get; init; }

    /// <summary>The opt-in setting for native sessions.</summary>
    public const string NativeModeKey = "native_mode";

    /// <summary>The provider type.</summary>
    public const string ProviderType = "codex-cli";

    /// <summary>The key of the command.</summary>
    public const string CommandKey = "command";

    /// <summary>The key of the home.</summary>
    public const string HomeKey = "codex_home";

    /// <summary>The key of the variables.</summary>
    public const string EnvironmentKey = "env";

    /// <summary>
    /// Variables CodeAlta sets itself: a provider that sets them would undo what keeps the home of CodeAlta its own.
    /// </summary>
    private static readonly string[] ReservedVariables = ["CODEX_HOME", "CODEX_SQLITE_HOME"];

    // These options belong to API providers or other CLI adapters. Codex uses its own profile.
    private static readonly string[] UnsupportedNativeSettings =
    [
        "anthropic_api_key", "api_key", "api_key_env", "api_key_secret", "api_url", "auth_source", "account_id",
        "organization_id", "project_id", "project", "location", "models_dev_provider_id", "extra_body", "request",
        "model_request", "network_timeout_seconds", "service_tier", "text_verbosity", "include_encrypted_reasoning",
        "model_discovery", "response_transport", "send_responses_beta_header", "send_installation_id",
        "installation_id_source", "experimental", "github_enterprise_url", "github_token_env", "copilot_token_env",
        "enable_model_policies", "include_preview_models",
    ];

    /// <summary>Reads the settings of a provider.</summary>
    /// <param name="settings">The section of the provider.</param>
    public static CodexCliSettings Read(PluginProviderSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var environment = settings.GetMap(EnvironmentKey)
            .Where(static pair => !ReservedVariables.Contains(pair.Key, StringComparer.OrdinalIgnoreCase))
            .ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.Ordinal);
        return new CodexCliSettings(settings.GetString(CommandKey), settings.GetString(HomeKey), environment)
        {
            NativeMode = settings.GetBoolean(NativeModeKey) == true,
        };
    }

    /// <summary>Checks the settings of a provider.</summary>
    /// <param name="settings">The section of the provider.</param>
    /// <returns>The problems, each in a sentence.</returns>
    public static IReadOnlyList<string> Validate(PluginProviderSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var problems = new List<string>();
        if (settings.Values.ContainsKey(NativeModeKey) && settings.GetBoolean(NativeModeKey) is null)
        {
            problems.Add("Native Codex mode must be a boolean.");
        }

        if (settings.GetBoolean(NativeModeKey) == true)
        {
            ValidateNative(settings, problems);
        }

        foreach (var name in settings.GetMap(EnvironmentKey).Keys)
        {
            if (ReservedVariables.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                problems.Add($"{name} is set by CodeAlta: use the Codex home setting instead.");
            }
        }

        if (settings.GetString(HomeKey) is { } home)
        {
            string full;
            try
            {
                full = CodexAppServerHome.Resolve(home, Path.GetTempPath(), settings.ProviderKey);
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                problems.Add($"The Codex home '{home}' is not a valid folder.");
                return problems;
            }

            var userCodex = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), ".codex");
            if (settings.GetBoolean(NativeModeKey) != true && string.Equals(Path.TrimEndingDirectorySeparator(full), userCodex, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
            {
                problems.Add("The Codex home cannot be ~/.codex: CodeAlta writes the config.toml of its home, which would replace the one of your Codex.");
            }
        }

        return problems;
    }

    private static void ValidateNative(PluginProviderSettings settings, List<string> problems)
    {
        foreach (var key in UnsupportedNativeSettings)
        {
            // Legacy config files may contain blank text fields or empty request tables.
            if (!settings.Values.TryGetValue(key, out var value) || value is null ||
                value is string text && string.IsNullOrWhiteSpace(text) ||
                value is IReadOnlyDictionary<string, object?> { Count: 0 }) continue;
            problems.Add($"Native Codex does not support {key}.");
        }

        // The original provider permitted a placeholder args = [] but never forwarded CLI flags.
        if (settings.Values.TryGetValue("args", out var args) && args is not IReadOnlyList<object?> { Count: 0 })
            problems.Add("Native Codex does not support args.");

        foreach (var key in new[] { CommandKey, HomeKey, "permission_mode", "single_model_id", "models_include_regex" })
        {
            if (settings.Values.TryGetValue(key, out var value) && value is not string)
                problems.Add($"{key} must be a string.");
        }

        if (settings.PermissionMode is { } mode && !CodexCliSession.PermissionModes.Contains(mode, StringComparer.Ordinal))
        {
            problems.Add($"permission_mode must be one of {string.Join(", ", CodexCliSession.PermissionModes)}.");
        }

        if (settings.GetString(HomeKey) is { } home && !CodexAppServerHome.IsNativeProfilePath(home))
        {
            problems.Add("codex_home must be an absolute path or a path relative to your home directory (~/).");
        }

        if (settings.GetString("models_include_regex") is { } filter)
        {
            try
            {
                _ = new Regex(filter, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            }
            catch (RegexParseException)
            {
                problems.Add("models_include_regex must be a valid .NET regular expression.");
            }
        }
    }

    /// <summary>Gets the home of a provider.</summary>
    /// <param name="userDataDirectory">The folder of the data of CodeAlta.</param>
    /// <param name="providerKey">The key of the provider.</param>
    public string ResolveHome(string userDataDirectory, string providerKey) => CodexAppServerHome.Resolve(NativeMode && ConfiguredHome is null ? CodexAppServerHome.NativeDefault : ConfiguredHome, userDataDirectory, providerKey);
}
