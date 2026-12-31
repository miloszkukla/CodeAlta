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
        var dialog = new LibraryWindow($"Search · {term}", "No matches. The index may still be updating.", async token =>
        {
            var results = await Services.Search.QueryAsync(new(_epoch, term, null, _window.SpaceId, null, 100, false, "words",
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
