using Avalonia.Controls;
using Avalonia.Interactivity;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Native;

internal sealed partial class WorkspacePane
{
    private void SearchClick(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        var query = new TextBox { Text = _window.MainPane.Search.Text, PlaceholderText = "Search messages, projects, plans, skills and help", MaxLength = 500 };
        if (!await LibraryWindow.AskAsync(_window, "Search workspace", query, "Search") || string.IsNullOrWhiteSpace(query.Text)) return;
        var term = query.Text.Trim();
        var recent = false;
        var mode = "auto";
        var dialog = new LibraryWindow($"Search · {term}", "No matches. The index may still be updating.", async token =>
        {
            var results = await Services.Search.QueryAsync(new(_epoch, term, null, _window.SpaceId, null, 100, false, mode,
                recent ? "recent" : null), token);
            Check(results.Status, results.Status == "disabled" ? "Search is disabled for this profile." : null);
            return results.Hits.Select(hit =>
            {
                List<LibraryAction> actions = [];
                if (hit.SessionId is { } id)
                    actions.Add(new("Open session", view => { view.Finish(id); return Task.CompletedTask; }));
                if (_workspace.Projects.FirstOrDefault(p => p.Id == hit.ProjectId) is { } project)
                    actions.Add(new("Open project", view =>
                    {
                        _window.Active.Open(project, null);
                        view.Finish();
                        return Task.CompletedTask;
                    }));
                return new LibraryEntry(hit.Title, $"{hit.Kind} · {hit.At.LocalDateTime:g}", _ => Task.FromResult(hit.Snippet), [.. actions]);
            }).ToList();
        });
        dialog.Command("Automatic", _ => { mode = "auto"; return Task.CompletedTask; });
        dialog.Command("Words", _ => { mode = "words"; return Task.CompletedTask; });
        dialog.Command("Meaning", async view =>
        {
            var status = await Services.Search.StatusAsync(new(_epoch), view.Token);
            Check(status.Status);
            if (status.Semantic?.Enabled != true)
            {
                await SearchSettingsAsync(view);
                status = await Services.Search.StatusAsync(new(_epoch), view.Token);
                if (status.Semantic?.Enabled != true) return;
            }
            mode = "meaning";
        });
        dialog.Command("Relevance", _ => { recent = false; return Task.CompletedTask; });
        dialog.Command("Recent first", _ => { recent = true; return Task.CompletedTask; });
        dialog.Command("New search", async view =>
        {
            var next = new TextBox { Text = term, MaxLength = 500 };
            if (!await LibraryWindow.AskAsync(view, "Search workspace", next, "Search") || string.IsNullOrWhiteSpace(next.Text)) return;
            term = next.Text.Trim();
            view.Retitle($"Search · {term}");
        });
        await ShowLibraryAsync(dialog);
    });

    private async Task SearchSettingsAsync(LibraryWindow owner)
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
