using Avalonia.Controls;
using Avalonia.Interactivity;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Native;

internal sealed partial class WorkspacePane
{
    // Keep the index in step with the actual menu. Only a current menu item can be opened from a hit.
    private Dictionary<string, MenuItem> WorkspaceCommands() =>
        ((MenuFlyout)WorkspaceMenu.Flyout!).Items.OfType<MenuItem>()
            .Where(item => item.Header is string && item.IsVisible && item.IsEnabled)
            .ToDictionary(item => "native/" + ((string)item.Header!).TrimEnd('…'), StringComparer.Ordinal);

    private void IndexWorkspaceCommands()
    {
        if (_window.Services is null) return;
        var entries = WorkspaceCommands().Select(kv => new LocalSearchCommand(kv.Key,
            ((string)kv.Value.Header!).TrimEnd('…'), "Workspace", null, null, null));
        Services.Search.RegisterCommands(new(_epoch, [.. entries]));
    }

    private void SearchClick(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        var space = _window.SpaceId;
        var hit = await SearchAsync(_window, space, _window.MainPane.Search.Text ?? "");
        await OpenHitAsync(hit, space);
    });

    private Task<LocalSearchHit?> SearchAsync(Window owner, string? space, string? initialQuery) =>
        new NativeSearchWindow(Services.Search, _epoch, _workspace, space, SearchSettingsAsync, initialQuery, _window.MainPane.WorkspaceCommands().Keys)
            .ShowDialog<LocalSearchHit?>(owner);

    private async Task OpenHitAsync(LocalSearchHit? hit, string? space)
    {
        if (hit is null) return;
        if (hit.Kind == "command" && hit.Ref.StartsWith("command:", StringComparison.Ordinal) &&
            _window.MainPane.WorkspaceCommands().TryGetValue(hit.Ref["command:".Length..], out var command))
            command.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        else if (hit.SessionId is { } id) await ResumeAsync(id);
        else if (_workspace.InSpace(space).Projects.FirstOrDefault(p => p.Id == hit.ProjectId) is { } project)
            _window.Active.Open(project, null, space: space);
    }

    private async Task SearchSettingsAsync(Window owner)
    {
        var search = Services.Search;
        var dialog = new LibraryWindow("Search index and models", "No search index.", async token =>
        {
            var status = await search.StatusAsync(new(_epoch), token);
            Check(status.Status);
            if (status.Settings is not { } settings) return [];
            Task Save(LocalSearchSettings next)
            {
                Check(search.SaveSettings(new(_epoch, next)).Status);
                return Task.CompletedTask;
            }
            var entries = new List<LibraryEntry>
            {
                new("Local search", settings.Enabled ? "Enabled" : "Disabled", _ => Task.FromResult(
                    $"{status.Sessions:N0} sessions · {status.Chunks:N0} passages · {status.Kilobytes / 1024d:N1} MB\n\n" +
                    $"{status.JournalsDone:N0} of {status.JournalsTotal:N0} journals scanned. {status.LastError}"),
                    new(settings.Enabled ? "Disable" : "Enable", _ => Save(settings with { Enabled = !settings.Enabled })),
                    new(settings.Sessions ? "Exclude sessions" : "Include sessions", _ => Save(settings with { Sessions = !settings.Sessions })),
                    new("Reindex", _ => { Check(search.Reindex(new(_epoch, null)).Status); return Task.CompletedTask; })),
            };
            foreach (var project in _workspace.InSpace(_window.SpaceId).Projects)
            {
                var excluded = settings.ExcludedProjects.Contains(project.Id);
                entries.Add(new(project.Name, excluded ? "Excluded project" : "Included project", _ => Task.FromResult(project.Folder),
                    new LibraryAction(excluded ? "Include" : "Exclude", _ =>
                    {
                        Check(search.SetExcluded(new(_epoch, "project", project.Id, !excluded)).Status);
                        return Task.CompletedTask;
                    })));
            }
            if (status.Semantic is not { Supported: true } meaning) return entries;
            foreach (var model in meaning.Models)
            {
                var active = meaning.Enabled && meaning.ModelId == model.Id;
                var download = meaning.Download;
                var downloading = download.ModelId == model.Id && download.State == "downloading";
                var state = active ? meaning.State : model.Installed ? "Installed" : "Available";
                var progress = downloading ? $"Downloaded {download.ReceivedKilobytes / 1024d:N1} of {download.TotalKilobytes / 1024d:N1} MB" :
                    active ? $"{meaning.Embedded:N0} of {meaning.Total:N0} passages indexed. {meaning.Error}" : "";
                List<LibraryAction> actions = [];
                if (active)
                {
                    actions.Add(new("Turn off", _ => { Check(search.TurnOffMeaning(new(_epoch)).Status); return Task.CompletedTask; }));
                    actions.Add(new(meaning.State == "paused" ? "Resume" : "Pause", _ =>
                    {
                        Check(search.PauseMeaning(new(_epoch, meaning.State != "paused")).Status);
                        return Task.CompletedTask;
                    }));
                }
                else actions.Add(new("Use model", async view =>
                {
                    if ((!model.Installed || !meaning.RuntimeInstalled) && !await view.ConfirmAsync(
                        $"Download the required files for {model.Name} ({model.Kilobytes / 1024d:N0} MB model plus runtime) and index locally?", "Download and enable")) return;
                    Check(search.TurnOnMeaning(new(_epoch, model.Id)).Status);
                }));
                if (downloading) actions.Add(new("Cancel download", _ =>
                {
                    Check(search.CancelDownload(new(_epoch)).Status);
                    return Task.CompletedTask;
                }));
                if (!active && model.Installed) actions.Add(new("Delete model", async view =>
                {
                    if (await view.ConfirmAsync($"Delete the local copy of {model.Name}?", "Delete"))
                        Check((await search.DeleteModelAsync(new(_epoch, model.Id), view.Token)).Status);
                }));
                entries.Insert(1, new(model.Name, $"Search by meaning · {state}", _ => Task.FromResult(
                    $"{model.Summary}\n\n{model.Author} · {model.License} · {model.Kilobytes / 1024d:N0} MB\n\n{progress}"), [.. actions]));
            }
            return entries;
        });
        await dialog.ShowDialog(owner);
    }

    private void EditorsClick(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        if (_window.Active._current is not { Project: { } project } tab)
            throw new InvalidOperationException("Open a project to use an external editor.");
        var editors = new ExternalEditorsService(new ExternalEditors(() => DesktopPreferences.Load(_options.DataRoot).ExternalEditor),
            choice =>
            {
                var updated = DesktopPreferences.Load(_options.DataRoot) with { ExternalEditor = choice };
                if (!updated.Save(_options.DataRoot)) throw new InvalidOperationException("Unable to save the editor preference.");
            }, _host.ProjectCatalog, _epoch, async (id, ct) => await DesktopApplication.SessionFolderAsync(_host, id, ct));
        async Task OpenFolderAsync(LibraryWindow view, string target)
        {
            var result = await editors.OpenFolderAsync(new(_epoch, project.Id, tab.Session?.Id, target), view.Token);
            Check(result.Status);
            view.Finish();
        }
        var dialog = new LibraryWindow($"External editor · {project.Name}", "No installed editors found.", async token =>
        {
            var found = await editors.ListAsync(new(true), token);
            Check(found.Status);
            return found.Editors.Select(editor => new LibraryEntry(editor.Name, found.Current?.Id == editor.Id ? "Current editor" : "Installed",
                _ => Task.FromResult(editor.Program), new LibraryAction("Use as default", async view =>
                {
                    var changed = await editors.SetAsync(new(editor.Id), view.Token);
                    Check(changed.Status);
                }))).ToList();
        });
        dialog.Command("Show in file manager", view => OpenFolderAsync(view, "explorer"));
        dialog.Command("Open in default editor", view => OpenFolderAsync(view, "editor"));
        await dialog.ShowDialog(_window);
    });
}
