using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Native;

internal sealed partial class NativeExtensions
{
    internal async Task<IReadOnlyList<LibraryEntry>> PluginsAsync(CancellationToken token)
    {
        var result = await _plugins.ListAsync(new(_epoch, _project?.Id), token);
        Check(result.Status);
        var rows = new List<LibraryEntry>();
        Diagnostics(rows, result.Problems, result.Omitted);
        var sources = result.Plugins.ToList();
        foreach (var definition in _builtIns)
        {
            var configured = sources.FirstOrDefault(plugin => plugin.Kind == "Config" &&
                string.Equals(plugin.Id, definition.Id, StringComparison.OrdinalIgnoreCase));
            if (configured is not null) sources.Remove(configured);
            var enabled = configured?.EnabledGlobal ?? definition.EnabledByDefault;
            rows.Add(Plugin(new(definition.Id, definition.DisplayName, definition.Description, "Built-in", "Global", enabled,
                null, enabled, State(enabled))));
        }
        rows.AddRange(sources.Select(Plugin));
        return rows;
    }

    private LibraryEntry Plugin(PluginsEntry plugin)
    {
        var info = new List<string?> { $"{plugin.Name} · {plugin.Id} · {plugin.Version}", plugin.Author, plugin.Description, plugin.Path,
            plugin.RuntimeMessage };
        if (plugin.Changed) info.Add("Source changed on disk.");
        if (plugin.DisabledByRepository) info.Add("Disabled by the repository.");
        if (plugin.Git is { } git) info.AddRange([git.Repo, git.Commit, git.Admission, git.Reason]);
        if (plugin.Errors is { } errors) info.AddRange(errors);
        var actions = new List<LibraryAction>();
        if (plugin.Scope is ("Global" or "Project") && !plugin.DisabledByRepository)
        {
            void Add(string action) => actions.Add(new($"{action}…", window => ChangePluginAsync(window, plugin, action)));
            if (plugin.Git is null || plugin.Git.Actions.Contains("enable")) Add(Toggle(plugin.Enabled));
            if (plugin.Loadable && plugin.Enabled && (plugin.Git is null || plugin.Git.Actions.Contains("reload"))) Add("Reload");
            if (plugin.Folder is not null && plugin.Git is null) Add("Move to trash");
        }
        var subtitle = $"{plugin.Scope} · {plugin.Kind} · {plugin.Runtime ?? plugin.State} · {plugin.Id}";
        return new(plugin.Name, subtitle, _ => Task.FromResult(string.Join("\n\n", info.Where(s => !string.IsNullOrWhiteSpace(s)))), [.. actions]);
    }

    private async Task ChangePluginAsync(LibraryWindow view, PluginsEntry plugin, string action)
    {
        var package = new PluginsPackageRequest(_epoch, _project?.Id, plugin.Scope, plugin.Id, plugin.Git?.Key);
        var warning = $"{action} {plugin.Id} ({plugin.Scope})?\n\n{plugin.Path ?? plugin.Git?.Repo}";
        if (action is "Enable" or "Reload") warning += "\nOnly run trusted plugins. Plugin code can execute with your account’s permissions.";
        if (action == "Move to trash") warning += "\nThe entire plugin folder will be moved to the trash.";
        if (action != "Enable")
        {
            var affected = _plugins.ProviderSessions(new(_epoch, plugin.Id, plugin.Scope, plugin.Git?.Key));
            if (affected.Sessions > 0)
                warning += $"\nThis will stop {affected.Sessions} active turns using {string.Join(", ", affected.Providers)}.";
            else if (affected.Status != "ok") warning += "\nActive turns using this plugin may stop.";
        }
        if (!await view.ConfirmAsync(warning.Trim(), action)) return;
        var result = action switch
        {
            "Reload" => await _plugins.ReloadAsync(package, view.Token),
            "Move to trash" => await _plugins.DeleteAsync(package, view.Token),
            _ => await _plugins.SetEnabledAsync(new(_epoch, _project?.Id, plugin.Scope, plugin.Id, !plugin.Enabled, plugin.Git?.Key), view.Token),
        };
        Check(result.Status, result.Message);
        if (!result.Applied && action is "Enable" or "Disable")
            await view.ConfirmAsync("Configuration saved. Restart CodeAlta in the affected project for this change to take effect.", "OK");
    }
}
