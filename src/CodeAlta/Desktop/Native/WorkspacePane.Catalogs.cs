using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Documentation;
using CodeAlta.Catalog.WorkItems;
using CodeAlta.Orchestration.Runtime;
using CodeAlta.Orchestration.Runtime.SystemPrompts;

namespace CodeAlta.Desktop.Native;

internal sealed partial class WorkspacePane
{
    private NativeServices Services => _window.Services ?? throw new InvalidOperationException("The desktop is still starting.");
    private NativeWork ActiveWork => Services.Work(_window.Active._current?.ScopedSpaceId ?? _window.SpaceId);
    private RemoteWindow? _remoteWindow;
    private static void Check(string status, string? message = null)
    {
        if (status != "ok") throw new InvalidOperationException(message ?? $"The operation could not be completed ({status}).");
    }

    private async Task ResumeAsync(string? id)
    {
        await ReloadAsync();
        if (id is null) return;
        var session = _workspace.Sessions.FirstOrDefault(s => s.Id == id)
            ?? throw new InvalidOperationException("The session is not available. Check the archive or refresh the workspace.");
        _window.Active.Open(_workspace.Projects.FirstOrDefault(p => p.Id == session.ProjectId), session);
    }

    private async Task ShowLibraryAsync(LibraryWindow dialog) => await ResumeAsync(await dialog.ShowDialog<string?>(_window));

    private void MachinesClick(object? sender, RoutedEventArgs e) => _ = RunAsync(() =>
    {
        if (_remoteWindow is { IsVisible: true }) _remoteWindow.Activate();
        else if (Services.Remote is { } remote)
        {
            _remoteWindow = new RemoteWindow(remote);
            _remoteWindow.Closed += (_, _) => _remoteWindow = null;
            _remoteWindow.Show(_window);
        }
        return Task.CompletedTask;
    });

    private void AutomationsClick(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        var dialog = new AutomationWindow(Services.Automations, _epoch, _workspace, _window.Active._current?.Project?.Id);
        await ResumeAsync(await dialog.ShowDialog<string?>(_window));
    });

    private void ArtifactsClick(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        if (_current?.ScopedProject is { } scope) await OpenArtifactsAsync(_window, scope);
    });

    private async Task OpenArtifactsAsync(Window owner, NativeProject scope)
    {
        ArtifactWindow? dialog = null;
        dialog = new ArtifactWindow(_host, scope, _epoch, Services.Commands, url => BrowseAsync(dialog!, url));
        await dialog.ShowDialog(owner);
        await ReloadAsync();
    }

    private void BookmarksClick(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        var service = Services.Bookmarks;
        var dialog = new LibraryWindow("Bookmarks", "Bookmark an open session to find it here.", async token =>
        {
            var list = await service.ListAsync(new(_epoch), token);
            Check(list.Status);
            return list.Bookmarks.Select(item => new LibraryEntry(item.Label ?? item.SessionTitle, $"{item.Kind} · {item.CreatedAt.LocalDateTime:g}",
                _ => Task.FromResult(item.SessionTitle + "\n\n" + item.Excerpt),
                new("Open session", async view =>
                {
                    var location = await service.ResolveAsync(new(_epoch, item.Id), view.Token);
                    Check(location.Status);
                    view.Finish(location.SessionId);
                }),
                new("Rename", async view =>
                {
                    var name = new TextBox { Text = item.Label, PlaceholderText = "Bookmark name" };
                    if (await LibraryWindow.AskAsync(view, "Rename bookmark", name, "Save"))
                        Check((await service.RenameAsync(new(_epoch, item.Id, name.Text), view.Token)).Status);
                }),
                new("Remove", async view =>
                {
                    if (await view.ConfirmAsync("Remove this bookmark?", "Remove"))
                        Check((await service.RemoveAsync(new(_epoch, item.Id), view.Token)).Status);
                }))).ToList();
        });
        if (_window.Active._current?.Session is { } session)
            dialog.Command("Bookmark this session", async view =>
                Check((await service.AddAsync(new(_epoch, session.Id, null, null), view.Token)).Status));
        await ShowLibraryAsync(dialog);
    });

    private void RemindersClick(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        var service = Services.Reminders;
        var session = _window.Active._current?.Session;
        var dialog = new LibraryWindow(session is null ? "Active reminders" : $"Reminders · {session.Title}",
            session is null ? "Select a session to create a reminder." : "No reminders for this session.", async token =>
        {
            var rows = new List<LibraryEntry>();
            IEnumerable<string> ids = session is null ? service.Active(new(_epoch), token).Sessions.Select(s => s.SessionId) : [session.Id];
            foreach (var id in ids)
            {
                var response = await service.List(new(_epoch, id), token);
                Check(response.Status);
                foreach (var row in response.Reminders)
                {
                    var target = _workspace.Sessions.FirstOrDefault(s => s.Id == id)?.Title ?? id;
                    rows.Add(new(row.Preview, $"{row.State} · {row.DueAt?.LocalDateTime:g}", async ct =>
                    {
                        var details = await service.Detail(new(_epoch, id, row.Id), ct);
                        Check(details.Status);
                        return $"{target}\n\n{details.Content}\n\n{row.FiredCount} / {row.RepeatCount} delivered · every {row.DelaySeconds}s\n\n{row.LastError}";
                    }, new("Open session", view => { view.Finish(id); return Task.CompletedTask; }),
                    new("Edit", async view =>
                    {
                        var detail = await service.Detail(new(_epoch, id, row.Id), view.Token);
                        Check(detail.Status);
                        var edit = new TextBox { Text = detail.Content, MaxLength = 4096, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, Height = 140 };
                        if (await LibraryWindow.AskAsync(view, "Edit reminder", edit, "Save"))
                            Check((await service.Save(new(_epoch, id, row.Id, detail.EditRevision!, edit.Text ?? ""), view.Token)).Status);
                    }), new("Delete", async view =>
                    {
                        if (await view.ConfirmAsync("Delete this reminder?", "Delete"))
                            Check(service.Delete(new(_epoch, id, row.Id, row.Id), view.Token).Status);
                    })));
                }
            }
            return rows;
        });
        if (session is not null) dialog.Command("New reminder", async view =>
        {
            var text = new TextBox { PlaceholderText = "Prompt to send to this session", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 110, MaxLength = 4096 };
            var minutes = new NumericUpDown { Minimum = 1, Maximum = 1440, Value = 15, FormatString = "0" };
            var count = new NumericUpDown { Minimum = 1, Maximum = 20, Value = 1, FormatString = "0" };
            var form = new StackPanel { Spacing = 8, Children = { text, new TextBlock { Text = "Interval in minutes" }, minutes,
                new TextBlock { Text = "Number of deliveries while CodeAlta is open" }, count } };
            if (await LibraryWindow.AskAsync(view, "New reminder", form, "Schedule"))
                Check((await service.Create(new(_epoch, session.Id, text.Text ?? "", (int)(minutes.Value ?? 1) * 60, (int)(count.Value ?? 1)), view.Token)).Status);
        });
        await ShowLibraryAsync(dialog);
    });

    private void ArchiveClick(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        await ShowLibraryAsync(new LibraryWindow("Archived sessions", "No archived sessions.", async token =>
        {
            var snapshot = await _host.WorkspaceReads.ReadSnapshotAsync(token);
            return snapshot.Sessions.Where(s => s.ViewState is { Archived: true }).OrderByDescending(s => s.UpdatedAt)
                .Select(s => new LibraryEntry(SessionRuntimeService.ListedTitle(s, null, null), $"{s.ProviderKey} · {s.UpdatedAt.LocalDateTime:g}",
                    _ => Task.FromResult(s.WorkspacePath ?? s.SessionId),
                    new LibraryAction("Restore session", async view =>
                    {
                        var result = await _host.Commands.SetSessionArchivedAsync(s.SessionId, archived: false, withChildren: false);
                        Check(result.Status);
                        view.Finish(s.SessionId);
                    }))).ToList();
        }));
    });

    private void WorkItemsClick(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        var service = ActiveWork.WorkItems;
        var scope = _window.Active._current?.Project;
        var dialog = new LibraryWindow(scope is null ? "Work items" : $"Work items · {scope.Name}", "No saved tasks or plans.", async token =>
        {
            var response = await service.ListAsync(new(_epoch, scope is null ? null : [scope.Id]), token);
            Check(response.Status);
            var rows = new List<LibraryEntry>();
            foreach (var project in response.Projects)
            foreach (var item in project.Tasks.Concat(project.Plans))
            {
                var id = project.ProjectId;
                var name = _workspace.Projects.FirstOrDefault(p => p.Id == id)?.Name;
                LibraryAction Action(string title, string verb) => new(title, async view =>
                {
                    if (verb.StartsWith("start_", StringComparison.Ordinal) && !await view.ConfirmAsync(
                        $"Start work on “{item.Title}” in {name}?", title)) return;
                    var result = await service.ActAsync(new(_epoch, id, item.Kind, item.Id, verb), view.Token);
                    Check(result.Status, result.Message);
                    if (result.SessionId is { } sid) view.Finish(sid);
                });
                List<LibraryAction> actions = [Action("Start session", "start_session"), Action("Start in worktree", "start_worktree")];
                if (item.Kind == WorkItemKinds.Task)
                    actions.AddRange([Action("Complete", "complete"), Action("Later", "later"), Action("Reopen", "reopen")]);
                rows.Add(new(item.Title, $"{name} · {item.Kind} · {item.Status}", async ct =>
                {
                    var detail = await service.ReadAsync(new(_epoch, id, item.Kind, item.Id), ct);
                    Check(detail.Status);
                    return detail.Markdown ?? item.Summary ?? "";
                }, actions.ToArray()));
            }
            return rows;
        });
        await ShowLibraryAsync(dialog);
    });

    private void IssuesClick(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        if (_window.Active._current?.Project is not { } project)
            throw new InvalidOperationException("Open a project to see its issues and pull requests.");
        var issues = ActiveWork.Issues;
        var sources = await issues.SourcesAsync(new(_epoch, project.Id), _lifetime.Token);
        Check(sources.Status);
        var kinds = sources.Sources.SelectMany(s => s.Kinds.Select(k => (s.Service, s.Name, Kind: k))).ToList();
        if (kinds.Count == 0) throw new InvalidOperationException("No issue tracker is configured for this project.");
        var index = 0;
        var filter = "open";
        var dialog = new LibraryWindow($"Issues and pull requests · {project.Name}", "No matching items.", async token =>
        {
            var source = kinds[index];
            var page = await issues.ListAsync(new(_epoch, project.Id, source.Service, source.Kind, filter, null, 100), token);
            Check(page.Status, page.Problem);
            return page.Items.Select(item =>
            {
                LibraryAction Start(string label, bool worktree) => new(label, async view =>
                {
                    if (!await view.ConfirmAsync($"Start a new session to work on “{item.Title}”?", label)) return;
                    var result = await issues.StartAsync(new(_epoch, project.Id, source.Service, source.Kind, item.Id, worktree, null), view.Token);
                    Check(result.Status, result.Message);
                    view.Finish(result.SessionId);
                });
                return new LibraryEntry($"{item.Id} · {item.Title}", $"{source.Name} · {item.State} · {item.Author}", async ct =>
                {
                    var detail = await issues.ReadAsync(new(_epoch, project.Id, source.Service, source.Kind, item.Id), ct);
                    Check(detail.Status);
                    return item.Url + "\n\n" + detail.Body + string.Concat((detail.Comments ?? []).Select(c => $"\n\n**{c.Author}**\n\n{c.Body}"));
                }, Start("Start session", false), Start("Start in worktree", true));
            }).ToList();
        });
        dialog.Command("Choose tracker and filter", async view =>
        {
            var kind = new ComboBox { ItemsSource = kinds.Select(k => $"{k.Name} · {k.Kind.Replace('_', ' ')}").ToList(), SelectedIndex = index };
            var state = new ComboBox { ItemsSource = new[] { "open", "closed", "all" }, SelectedItem = filter };
            if (await LibraryWindow.AskAsync(view, "Choose items", new StackPanel { Spacing = 12, Children = { kind, state } }, "Show"))
            {
                if (kind.SelectedIndex >= 0) index = kind.SelectedIndex;
                filter = state.SelectedItem as string ?? "open";
            }
        });
        await ShowLibraryAsync(dialog);
    });

    private void HelpClick(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        var docs = new ShippedDocumentation(new FileSystemPromptContentLocator().GetRoots(new()).ShippedUserGuideRoot);
        string? query = null;
        var dialog = new LibraryWindow("CodeAlta user guide", "No matching pages.", async token =>
        {
            var pages = await Task.Run(() => string.IsNullOrWhiteSpace(query) ? docs.ListPages() :
                docs.Search(query).DistinctBy(hit => hit.Path).Select(hit => new ShippedDocumentationPageInfo(hit.Path, hit.Title)).ToList(), token);
            return pages.Select(page => new LibraryEntry(page.Title, page.Path,
                ct => Task.Run(() => docs.ReadPage(page.Path)?.ToMarkdown() ?? "Page unavailable.", ct))).ToList();
        });
        dialog.Command("Search page contents", async view =>
        {
            var box = new TextBox { Text = query, PlaceholderText = "Words to find, or clear to show all" };
            if (await LibraryWindow.AskAsync(view, "Search documentation", box, "Search")) query = box.Text;
        });
        await dialog.ShowDialog<string?>(_window);
    });
}
