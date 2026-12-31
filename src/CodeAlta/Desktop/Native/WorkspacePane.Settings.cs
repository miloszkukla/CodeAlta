using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using CodeAlta.Catalog;

namespace CodeAlta.Desktop.Native;

internal sealed partial class WorkspacePane
{
    private void OpenLink(string url)
    {
        void Post(Func<Task> action) => Dispatcher.UIThread.Post(() =>
        {
            if (!_lifetime.IsCancellationRequested) _ = RunAsync(action);
        });
        void Report(string message) => Post(() => { ShowError(message); return Task.CompletedTask; });

        DesktopDeepLinkCoordinator? coordinator = null;
        coordinator = new DesktopDeepLinkCoordinator(request => Post(async () =>
        {
            await ReloadAsync();
            var project = request.ProjectId is null ? null : _workspace.Projects.FirstOrDefault(p => p.Id == request.ProjectId)
                ?? throw new InvalidOperationException("The linked project is no longer available.");
            Open(project, null, newDraft: true, space: request.SpaceId);
            Prompt.Text = request.Prompt;
            if (request.PromptTruncated) ShowError("This external prompt was shortened. Review it before sending.");
        }), request => Post(async () =>
        {
            var approve = await ConfirmAsync("Add project from external link?",
                $"This link requests access to the following folder. Only add it if you trust its contents.\n\n{request.Folder}", "Add project");
            var result = await coordinator!.ResolveFolderConfirmationAsync(request.RequestId, approve, _lifetime.Token);
            if (result.Status != "canceled") Check(result.Status, result.Message);
        }), error => Report(error.Message), Report);
        coordinator.Attach(DesktopDeepLinkHost.Create(_host, Services.Commands,
            () => DesktopPreferences.Load(_options.DataRoot).DeepLinks, () => Services.Remote?.Startup.Servers.DeepLinksBlockedBy()));
        coordinator.RequestUrl(url);
    }

    private void SpacesClick(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        var catalog = _host.SpaceCatalog;
        var project = _window.Active._current?.Project;
        static void Validate(SpaceChange result)
        {
            if (!result.Succeeded) throw new InvalidOperationException(result.Message ?? $"Unable to change space ({result.Status}).");
        }

        Task SelectSpace(LibraryWindow view, SpaceDescriptor? space)
        {
            _window.SpaceId = space?.Id;
            Services.Canvases.Focus(space?.Id);
            Profile.Text = space?.Name ?? (_options.Developer ? "Developer" : _options.Profile is null ? "Local" : "Profile");
            _window.Active.Open(null, null, newDraft: true, space: space?.Id);
            view.Finish();
            return Task.CompletedTask;
        }

        var dialog = new LibraryWindow("Spaces and projects", "Create a space to group projects.", async token =>
        {
            var spaces = await catalog.LoadMembersAsync(includeArchived: false, cancellationToken: token);
            return spaces.Select(member =>
            {
                var space = member.Space;
                var projects = _workspace.Projects.Where(p => member.ProjectIds.Contains(p.Id)).Select(p => p.Name);
                List<LibraryAction> actions = [new("Use space", view => SelectSpace(view, space))];
                if (!space.IsDefault)
                {
                    actions.Add(new("Rename", async view =>
                    {
                        var name = new TextBox { Text = space.Name };
                        if (await LibraryWindow.AskAsync(view, "Rename space", name, "Save"))
                            Validate(await catalog.UpdateAsync(space.Id, new SpaceEdit(Name: name.Text), view.Token));
                    }));
                    if (project is not null)
                    {
                        var included = member.ProjectIds.Contains(project.Id);
                        actions.Add(new(included ? "Remove current project" : "Add current project", async view =>
                        {
                            if (!await view.ConfirmAsync($"Change membership of “{project.Name}” in “{space.Name}”?", "Apply")) return;
                            Validate(await catalog.AssignAsync(project.Id, included ? null : [space.Id], included ? [space.Id] : null, view.Token));
                        }));
                    }
                }
                return new LibraryEntry(space.Name, $"{member.ProjectIds.Count} projects" + (_window.SpaceId == space.Id ? " · Active" : ""),
                    _ => Task.FromResult($"{space.Description}\n\n{string.Join("\n", projects)}".Trim()), [.. actions]);
            }).ToList();
        });
        dialog.Command("All spaces", view => SelectSpace(view, null));
        dialog.Command("New space", async view =>
        {
            var name = new TextBox { PlaceholderText = "Space name" };
            if (await LibraryWindow.AskAsync(view, "New space", name, "Create"))
                Validate(await catalog.CreateAsync(name.Text ?? "", cancellationToken: view.Token));
        });
        await ShowLibraryAsync(dialog);
    });

    private void SettingsClick(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        var dialog = new LibraryWindow("Settings and MCP", "No settings found.", _ =>
        {
            var status = Services.Mcp.Status;
            var links = DesktopPreferences.Load(_options.DataRoot).DeepLinks;
            List<LibraryAction> actions = [new(status.Enabled ? "Stop server" : "Start server", async view =>
            {
                if (!status.Enabled && !await view.ConfirmAsync(
                    "Connected clients can control this workspace, run commands and capture the window. Start MCP for this run?", "Start server")) return;
                await Services.Mcp.SetEnabledAsync(!status.Enabled);
            })];
            if (status.Url is { } url) actions.Add(new("Copy URL", async _ => await _window.Clipboard!.SetTextAsync(url)));
            if (status.Token is { } token) actions.Add(new("Copy access token", async _ => await _window.Clipboard!.SetTextAsync(token)));
            return Task.FromResult<IReadOnlyList<LibraryEntry>>([
                new("Desktop MCP", status.State, _ => Task.FromResult(
                    $"Allow trusted MCP clients to work with CodeAlta for this run. Keep the access token private.\n\n{status.Url}\n{status.Error}".Trim()), [.. actions]),
                new("External links", links ? "Enabled" : "Disabled", _ => Task.FromResult(
                    "Allow codealta:// links to prepare new sessions. Review prompts before sending. This preference is shared with the standard desktop."),
                    new LibraryAction(links ? "Disable links" : "Enable links", _ =>
                    {
                        var settings = DesktopPreferences.Load(_options.DataRoot) with { DeepLinks = !links };
                        if (!settings.Save(_options.DataRoot)) throw new IOException("Unable to save desktop preferences.");
                        return Task.CompletedTask;
                    })),
                new("Search index and models", "Local search", _ => Task.FromResult(
                    "Manage indexing, exclude projects and choose a local model for search by meaning."),
                    new LibraryAction("Manage search", SearchSettingsAsync)),
                new("Profile", _options.Profile ?? (_options.Developer ? "Developer" : "Local"),
                    _ => Task.FromResult($"Catalog\n{_options.CatalogRoot}\n\nDesktop data\n{_options.DataRoot}")),
            ]);
        });
        await ShowLibraryAsync(dialog);
    });
}
