using System.Globalization;
using Tomlyn;
using Tomlyn.Model;
using Tomlyn.Serialization;
using Tomlyn.Text;

namespace CodeAlta.Catalog;

/// <summary>
/// A provider of the global configuration whose type is not a built-in one: a type a plugin runs, or one a newer
/// version wrote. The store keeps its section as written and resolves legacy aliases in memory.
/// </summary>
/// <param name="ProviderKey">The normalized key of the provider.</param>
/// <param name="ProviderType">The type after resolving legacy aliases, trimmed and in lowercase.</param>
/// <param name="Values">
/// The values of its section, by key: <see cref="string"/>, <see cref="long"/>, <see cref="double"/>, <see cref="bool"/>,
/// lists (<see cref="IReadOnlyList{T}"/> of these) and tables (<see cref="IReadOnlyDictionary{TKey, TValue}"/>).
/// </param>
public sealed record CodeAltaExternalProvider(string ProviderKey, string ProviderType, IReadOnlyDictionary<string, object?> Values);

public sealed partial class CodeAltaConfigStore
{
    private const string ProvidersSection = "providers";
    private const string LegacyCodexType = "codex-app-server";
    private const string CodexCliType = "codex-cli";

    // Both the plugin lookup and a config editor checking for unknown types must see the same owner.
    private static string ExternalProviderType(string type)
        => type.Equals(LegacyCodexType, StringComparison.OrdinalIgnoreCase) ? CodexCliType : type;

    /// <summary>
    /// Loads the providers of the global configuration whose type is not a built-in one, with the values of their sections.
    /// </summary>
    /// <returns>The providers, in the order of the file.</returns>
    /// <exception cref="InvalidDataException">The configuration cannot be parsed.</exception>
    /// <exception cref="IOException">The configuration cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the configuration is denied.</exception>
    public IReadOnlyList<CodeAltaExternalProvider> LoadGlobalExternalProviders()
    {
        var document = LoadGlobal();
        if (document.UnsupportedProviders.Count == 0 || (!ChangesGlobalContent && !File.Exists(_options.ConfigPath)))
        {
            return [];
        }

        try
        {
            var content = ChangesGlobalContent ? LoadGlobalConfigContent() : SharedTextFile.ReadAllText(_options.ConfigPath);
            return ReadExternalProviders(content, _options.ConfigPath, document);
        }
        catch (Exception ex) when (IsConfigLoadException(ex))
        {
            throw new InvalidDataException($"Failed to parse CodeAlta config '{_options.ConfigPath}'.", ex);
        }
    }

    // Both the editor draft and runtime registration must see the same aliases and settings.
    private static IReadOnlyList<CodeAltaExternalProvider> ReadExternalProviders(string content, string? sourcePath, CodeAltaConfigDocument document)
    {
        var options = string.IsNullOrWhiteSpace(sourcePath)
            ? TomlSerializerOptions.Default
            : TomlSerializerOptions.Default with { SourceName = sourcePath };
        var root = TomlSerializer.Deserialize<TomlTable>(content, options);
        if (root is null || !root.TryGetValue(ProvidersSection, out var value) || value is not TomlTable providers)
        {
            return [];
        }

        var external = new List<CodeAltaExternalProvider>();
        foreach (var (key, section) in providers)
        {
            if (section is not TomlTable table || NormalizeProviderKey(key) is not { } providerKey ||
                document.UnsupportedProviders.FirstOrDefault(provider => string.Equals(provider.ProviderKey, providerKey, StringComparison.OrdinalIgnoreCase)) is not { } unsupported)
            {
                continue;
            }

            var type = unsupported.ProviderType.Trim().ToLowerInvariant();
            var values = ToValues(table);
            // The former built-in provider always ran natively. Keep its key (also used by journals)
            // and leave the file untouched until the user explicitly saves this provider.
            if (values.GetValueOrDefault("type") is string original && original.Trim().Equals(LegacyCodexType, StringComparison.OrdinalIgnoreCase))
            {
                values["type"] = type;
                values["native_mode"] = true;
                values.TryAdd("display_name", "Codex App Server");
                // The old adapter resolved an omitted or blank command on PATH. Only a new
                // plugin configuration should opt into the downloaded binary by default.
                if (!values.TryGetValue("command", out var command) || command is string text && string.IsNullOrWhiteSpace(text))
                    values["command"] = "codex";
            }

            external.Add(new CodeAltaExternalProvider(providerKey, type, values));
        }

        return external;
    }

    /// <summary>
    /// Writes the section of a provider whose type is not a built-in one: <c>type</c>, then the values given, in the
    /// place of its section when it has one. The other sections of the file stay as they are.
    /// </summary>
    /// <param name="providerKey">The key of the provider.</param>
    /// <param name="providerType">Its type, which must not be a built-in one.</param>
    /// <param name="values">The values of its section, as <see cref="CodeAltaExternalProvider.Values"/> holds them; <c>type</c> is ignored.</param>
    /// <exception cref="ArgumentException">The key or the type is empty, or the type is a built-in one.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="values"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">A built-in provider has the key, or the store is read-only.</exception>
    /// <exception cref="InvalidDataException">The configuration cannot be parsed, or a value cannot be written.</exception>
    /// <exception cref="IOException">The configuration cannot be read or written.</exception>
    public void SaveGlobalExternalProvider(string providerKey, string providerType, IReadOnlyDictionary<string, object?> values)
    {
        ThrowIfReadOnly();
        var key = NormalizeProviderKey(providerKey) ?? throw new ArgumentException("The provider key is empty.", nameof(providerKey));
        ArgumentException.ThrowIfNullOrWhiteSpace(providerType);
        ArgumentNullException.ThrowIfNull(values);
        var type = providerType.Trim().ToLowerInvariant();
        if (NormalizeProviderType(string.Empty, type) is not null)
        {
            throw new ArgumentException($"'{type}' is the type of a built-in provider.", nameof(providerType));
        }

        if (NormalizeProviderType(key, type) is not null)
        {
            throw new InvalidOperationException($"The key '{key}' is the one of a built-in provider.");
        }

        var section = new TomlTable { ["type"] = type };
        foreach (var (name, value) in values)
        {
            if (string.Equals(name, "type", StringComparison.OrdinalIgnoreCase) || value is null)
            {
                continue;
            }

            section[name] = ToToml(value) ?? throw new InvalidDataException($"The setting '{name}' of provider '{key}' has a value that cannot be written.");
        }

        try
        {
            EditConfigFile(_options.ConfigPath, content =>
            {
                var (root, options) = ParseTable(content);
                var providers = root.TryGetValue(ProvidersSection, out var existing) && existing is TomlTable table ? table : new TomlTable();
                var written = FindKey(providers, key);
                if (written is not null && providers[written] is TomlTable current &&
                    NormalizeProviderType(key, current.TryGetValue("type", out var currentType) ? currentType as string : null) is not null)
                {
                    throw new InvalidOperationException($"The provider '{key}' is a built-in provider.");
                }

                providers[written ?? key] = section;
                root[ProvidersSection] = providers;
                return ConfigComments.Restore(content, TomlSerializer.Serialize(root, options));
            });
        }
        finally
        {
            Written();
        }
    }

    /// <summary>
    /// Removes the section of a provider whose type is not a built-in one.
    /// </summary>
    /// <param name="providerKey">The key of the provider.</param>
    /// <returns>Whether the section was removed; <see langword="false"/> when there is none, or it is the one of a built-in provider.</returns>
    /// <exception cref="InvalidDataException">The configuration cannot be parsed.</exception>
    /// <exception cref="IOException">The configuration cannot be read or written.</exception>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>).</exception>
    public bool RemoveGlobalExternalProvider(string providerKey)
    {
        ThrowIfReadOnly();
        if (NormalizeProviderKey(providerKey) is not { } key)
        {
            return false;
        }

        var removed = false;
        try
        {
            EditConfigFile(_options.ConfigPath, content =>
            {
                var (root, options) = ParseTable(content);
                if (!root.TryGetValue(ProvidersSection, out var existing) || existing is not TomlTable providers ||
                    FindKey(providers, key) is not { } written || providers[written] is not TomlTable section ||
                    !section.TryGetValue("type", out var type) || type is not string text || NormalizeProviderType(key, text) is not null)
                {
                    return content;
                }

                providers.Remove(written);
                if (providers.Count == 0)
                {
                    root.Remove(ProvidersSection);
                }

                removed = true;
                return ConfigComments.Restore(content, TomlSerializer.Serialize(root, options));
            });
        }
        finally
        {
            Written();
        }

        return removed;
    }

    // Never replace a plugin table with a partial built-in definition. Only an existing native
    // account is editable here, and reading the implicit legacy name must not write it back.
    private sealed record NativeProviderEdit(string OriginalKey, CodeAltaProviderDocument? Definition);

    private static void ApplyNativeProviderEdit(TomlTable root, NativeProviderEdit change)
    {
        if (!root.TryGetValue(ProvidersSection, out var value) || value is not TomlTable providers ||
            WrittenKey(providers, change.OriginalKey) is not { } key || providers[key] is not TomlTable section)
            throw new InvalidOperationException($"Provider '{change.OriginalKey}' no longer exists.");

        var type = section.TryGetValue("type", out var raw) ? (raw as string)?.Trim().ToLowerInvariant() : null;
        if (type != LegacyCodexType && !(type == CodexCliType && section.TryGetValue("native_mode", out var native) && native is true))
            throw new InvalidOperationException($"Provider '{change.OriginalKey}' is not a native Codex provider.");

        if (change.Definition is not { } edit)
        {
            providers.Remove(key);
            if (providers.Count == 0) root.Remove(ProvidersSection);
            return;
        }
        if (!string.Equals(key.Trim(), edit.ProviderKey, StringComparison.OrdinalIgnoreCase))
        {
            if (WrittenKey(providers, edit.ProviderKey) is not null)
                throw new InvalidOperationException($"Provider key '{edit.ProviderKey}' is already in use.");
            providers.Remove(key);
            providers[edit.ProviderKey] = section;
        }

        if (edit.Enabled is { } enabled && (!enabled || section.ContainsKey("enabled"))) section["enabled"] = enabled;
        if (type != LegacyCodexType || section.ContainsKey("display_name") || edit.DisplayName != "Codex App Server")
            Set("display_name", edit.DisplayName);
        Set("model", edit.Model);
        Set("reasoning_effort", edit.ReasoningEffort);

        void Set(string name, string? text)
        {
            if (NormalizeText(text) is { } setting) section[name] = setting;
            else section.Remove(name);
        }
    }

    private static string? WrittenKey(TomlTable table, string key)
        => table.Keys.FirstOrDefault(name => string.Equals(name.Trim(), key, StringComparison.OrdinalIgnoreCase));

    // A plugin owns the rest of its section, including any settings inside a model override.
    // The caller has verified the provider under the global file lock. Edit just its scope key,
    // preserving unknown keys, comments and the original type.
    private bool SaveExternalProviderScope(string key, string? modelId, string setting, string? value)
    {
        var found = false;
        try
        {
            EditConfigFile(_options.ConfigPath, content =>
            {
                var (root, options) = ParseTable(content);
                if (!root.TryGetValue(ProvidersSection, out var existing) || existing is not TomlTable providers ||
                    WrittenKey(providers, key) is not { } written || providers[written] is not TomlTable section)
                    return content;

                found = true;
                if (CodeAltaSandboxSettings.Text(modelId) is { } model)
                {
                    if (Table(section, "model_overrides") is not { } overrides) return content;
                    var id = WrittenKey(overrides, model) ?? model;
                    if (Table(overrides, id) is not { } entry || !Set(entry)) return content;
                    if (entry.Count == 0) overrides.Remove(id);
                    if (overrides.Count == 0) section.Remove("model_overrides");
                }
                else if (!Set(section)) return content;

                return ConfigComments.Restore(content, TomlSerializer.Serialize(root, options));
            });
            return found;
        }
        finally
        {
            Written();
        }

        TomlTable? Table(TomlTable parent, string name)
        {
            if (parent.TryGetValue(name, out var item))
                return item as TomlTable ?? throw new InvalidDataException("Expected a model override table.");
            if (value is null) return null;
            var table = new TomlTable();
            parent[name] = table;
            return table;
        }

        bool Set(TomlTable target)
        {
            if (value is null) return target.Remove(setting);
            if (target.TryGetValue(setting, out var previous) && Equals(value, previous)) return false;
            target[setting] = value;
            return true;
        }
    }

    private (TomlTable Root, TomlSerializerOptions Options) ParseTable(string content)
    {
        var options = TomlSerializerOptions.Default with
        {
            SourceName = _options.ConfigPath,
            MetadataStore = new TomlMetadataStore(),
            NewLine = content.Contains("\r\n", StringComparison.Ordinal) || (content.Length == 0 && OperatingSystem.IsWindows())
                ? TomlNewLineKind.CrLf
                : TomlNewLineKind.Lf,
        };
        try
        {
            return (string.IsNullOrWhiteSpace(content) ? new TomlTable() : TomlSerializer.Deserialize<TomlTable>(content, options) ?? new TomlTable(), options);
        }
        catch (Exception ex) when (IsConfigLoadException(ex))
        {
            throw new InvalidDataException($"Failed to parse CodeAlta config '{_options.ConfigPath}'.", ex);
        }
    }

    private static Dictionary<string, object?> ToValues(TomlTable table)
    {
        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in table)
        {
            values[key] = ToValue(value);
        }

        return values;
    }

    private static object? ToValue(object? value)
        => value switch
        {
            TomlTable table => ToValues(table),
            TomlTableArray tables => tables.Select(static table => (object?)ToValues(table)).ToArray(),
            TomlArray array => array.Select(ToValue).ToArray(),
            int number => (long)number,
            float number => (double)number,
            DateTime or DateTimeOffset or TomlDateTime => Convert.ToString(value, CultureInfo.InvariantCulture),
            _ => value,
        };

    private static object? ToToml(object value)
        => value switch
        {
            string or bool or long or double => value,
            int number => (long)number,
            float number => (double)number,
            IReadOnlyDictionary<string, object?> map => ToTomlTable(map),
            IReadOnlyDictionary<string, string> texts => ToTomlTable(texts.ToDictionary(static pair => pair.Key, static pair => (object?)pair.Value)),
            IEnumerable<object?> items => ToTomlArray(items),
            _ => null,
        };

    private static TomlTable? ToTomlTable(IReadOnlyDictionary<string, object?> map)
    {
        var table = new TomlTable(inline: true);
        foreach (var (name, item) in map)
        {
            if (item is null)
            {
                continue;
            }

            if (ToToml(item) is not { } converted)
            {
                return null;
            }

            table[name] = converted;
        }

        return table;
    }

    private static TomlArray? ToTomlArray(System.Collections.IEnumerable items)
    {
        var array = new TomlArray();
        foreach (var item in items)
        {
            if (item is null || ToToml(item) is not { } converted)
            {
                return null;
            }

            array.Add(converted);
        }

        return array;
    }
}
