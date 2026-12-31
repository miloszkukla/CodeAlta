using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Worktrees;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Orchestration.Hosting;

namespace CodeAlta.Desktop.Native;

/// <summary>Project edits use the same catalog admission, revision checks and scope validation as the desktop RPCs.</summary>
internal sealed partial class NativeProjects
{
    private readonly CodeAltaHost _host;
    private readonly string _epoch;
    private readonly CodeAltaConfigStore _config;
    private readonly WorkspaceService _workspace;
    private readonly WorktreesService _worktrees;
    private readonly SandboxSettingsService _sandbox;
    private readonly WorkItemsService _work;
    private readonly SubProjectsService _maps;
    private NativeSession? _session;

    internal NativeProjects(CodeAltaHost host, string epoch, WorkItemsService work, NativeSession? session)
    {
        (_host, _epoch, _work) = (host, epoch, work);
        _config = new CodeAltaConfigStore(host.CatalogOptions);
        _session = session;
        var git = new GitWorktreeService(host.CatalogOptions, _config);
        _workspace = new WorkspaceService(host.WorkspaceReads, host.ProjectCatalog, epoch, host.Commands.SwitchWorkFolderAsync, git);
        _sandbox = new SandboxSettingsService(_config, host.RuntimeService, host.Commands, host.ProjectCatalog, host.SpaceCatalog, epoch);
        _maps = new SubProjectsService(host.ProjectCatalog, new DesktopSpaceView(), epoch);
        _worktrees = new WorktreesService(git, host.ProjectCatalog,
            _config, host.RuntimeService.ListBusySessionFolders, epoch,
            async token => (await host.WorkspaceReads.ReadSnapshotAsync(token).ConfigureAwait(false)).Sessions,
            new DiskFolders(), new DesktopEditorView());
    }

    internal async Task<string?> ShowAsync(Window owner, string? active)
    {
        var dialog = new LibraryWindow("Projects", "Add a project folder to get started.", async token =>
        {
            var projects = await _host.ProjectCatalog.LoadAsync(token);
            return projects.OrderByDescending(p => p.Id == active).ThenBy(p => p.Archived)
                .ThenBy(p => p.DisplayName, StringComparer.CurrentCultureIgnoreCase).Select(Row).ToArray();
        });
        dialog.Command("Add folder…", async view =>
        {
            var selected = await view.StorageProvider.OpenFolderPickerAsync(new() { Title = "Add project folder" });
            if (selected.FirstOrDefault()?.TryGetLocalPath() is not { } path) return;
            var opened = await _workspace.OpenProjectAsync(new(_epoch, path, true), view.Token);
            Check(opened.Status);
        });
        try { return await dialog.ShowDialog<string?>(owner); }
        finally { await Task.WhenAll(_workspace.CloseImportsAsync(), _workspace.CloseSessionsAsync()); }
    }

    private LibraryEntry Row(ProjectDescriptor project)
    {
        var name = project.DisplayName;
        var status = project.Archived ? "Archived" : project.Kind.ToString();
        var actions = new List<LibraryAction>();
        if (project.Installed && project.ParentId is { } parent)
        {
            actions.Add(new(project.Archived ? "Show" : "Hide", async view =>
            {
                var response = await _maps.ShowInstalledAsync(new(_epoch, parent, project.Id, project.Archived), view.Token);
                Check(response.Status, response.Message);
            }));
            return new(name, $"Installed artifact · {project.ProjectPath}", _ => Task.FromResult(
                $"{project.Description}\n\n`{project.ProjectPath}`\n\n{(project.Archived ? "Hidden" : "Visible")} in the workspace."), [.. actions]);
        }
        if (!project.Archived)
        {
            actions.Add(new("New chat", view => { view.Finish(project.Id); return Task.CompletedTask; }));
            actions.Add(new("Rename", view => RenameAsync(view, project)));
            actions.Add(new("Privacy", view => PrivacyAsync(view, project)));
            actions.Add(new("Sandbox", view => SandboxAsync(view, project)));
            actions.Add(new("Plans folder", view => PlansAsync(view, project)));
            if (project.Kind == ProjectKind.Project)
            {
                actions.Add(new("Worktrees", view => WorktreesAsync(view, project)));
                actions.Add(new("Subprojects", view => SubprojectsAsync(view, project)));
            }
        }
        actions.Add(new(project.Archived ? "Restore" : "Archive", view => ArchiveAsync(view, project)));
        return new(name, $"{status} · {project.ProjectPath}", _ =>
        {
            var secure = _config.ReadProjectPseudonymized(project.ProjectPath, out var error);
            var privacy = error is not null ? "Unavailable" : secure == true ? "Confidential" : "Standard";
            var details = $"""
                {project.Description}

                **{status}**

                `{project.ProjectPath}`

                - Default branch · {project.DefaultBranch}
                - Privacy · {privacy}
                - Sandbox · {project.Sandbox ?? project.InheritedSandbox ?? "Inherited"}
                - Plans · {_config.LoadEffectivePlansFolder(project.ProjectPath)}
                """;
            return Task.FromResult(details);
        }, [.. actions]);
    }

    private async Task RenameAsync(LibraryWindow view, ProjectDescriptor project)
    {
        var snapshot = await _workspace.ReadProjectNameAsync(new(_epoch, project.Id, project.ProjectPath), view.Token);
        Check(snapshot.Status);
        var name = new TextBox { Text = snapshot.DisplayName, MaxLength = 256 };
        if (!await LibraryWindow.AskAsync(view, "Rename project", name, "Rename")) return;
        var value = name.Text?.Trim() ?? "";
        if (value.Length == 0) throw new InvalidOperationException("Enter a display name.");
        if (value == snapshot.DisplayName) return;
        var result = await _workspace.RenameProjectAsync(new(_epoch, project.Id, project.ProjectPath,
            snapshot.SourcePath!, snapshot.Revision!, value), view.Token);
        Check(result.Status);
    }

    private async Task ArchiveAsync(LibraryWindow view, ProjectDescriptor project)
    {
        var write = await PrepareArchiveAsync(_workspace, _epoch, project, view.Token);
        var action = write.Archived ? "Archive" : "Restore";
        var detail = write.Archived ? "Its files and session history will be kept." : "It will appear in the workspace again.";
        if (!await view.ConfirmAsync($"{action} {project.DisplayName}?\n\n{project.ProjectPath}\n\n{detail}", action)) return;
        Check((await _workspace.ArchiveProjectAsync(write with { Confirmed = true }, view.Token)).Status);
    }

    internal static async Task<WorkspaceArchiveProjectRequest> PrepareArchiveAsync(WorkspaceService workspace, string epoch,
        ProjectDescriptor project, CancellationToken token)
    {
        var request = new WorkspaceArchiveProjectRequest(epoch, project.Id, project.ProjectPath, project.Archived, !project.Archived, false, null, null);
        var evidence = await workspace.ArchiveProjectAsync(request, token);
        if (evidence.Status != "confirmation_required") Check(evidence.Status);
        if (evidence.Archived != project.Archived || evidence.Revision is null || evidence.SourcePath is null) Check("conflict");
        return request with { SourcePath = evidence.SourcePath, Revision = evidence.Revision };
    }

    private async Task PrivacyAsync(LibraryWindow view, ProjectDescriptor project)
    {
        var secure = _config.ReadProjectPseudonymized(project.ProjectPath, out var error) == true;
        if (error is not null) throw new InvalidOperationException("Project privacy settings could not be read.");
        var prompt = secure ? "Use standard privacy for future sessions? Existing confidential sessions remain confidential."
            : "Make this project confidential? CodeAlta will pseudonymize what its sessions send to providers.";
        if (!await view.ConfirmAsync($"{project.DisplayName}\n\n{prompt}", secure ? "Use standard privacy" : "Make confidential")) return;
        var result = await _workspace.SetProjectSecureAsync(new(_epoch, project.Id, !secure), view.Token);
        Check(result.Status);
        if (result.Secure == secure) throw new InvalidOperationException("The requested privacy setting could not be verified.");
    }

    private async Task SandboxAsync(LibraryWindow view, ProjectDescriptor project)
    {
        var settings = await _sandbox.ReadAsync(new(_epoch), view.Token);
        Check(settings.Status);
        var choices = settings.Profiles.Select(p => p.Name).Prepend("off").Distinct(StringComparer.OrdinalIgnoreCase).Prepend("Inherit").ToArray();
        var list = new ComboBox { ItemsSource = choices, HorizontalAlignment = HorizontalAlignment.Stretch };
        list.SelectedIndex = project.Sandbox is null ? 0 : Array.FindIndex(choices, p => p.Equals(project.Sandbox, StringComparison.OrdinalIgnoreCase));
        var form = Form(Info($"Sandbox for new sessions in {project.DisplayName}"), list,
            Info("Inherit uses the surrounding configuration. Choosing off disables sandboxing for this project."));
        if (!await LibraryWindow.AskAsync(view, "Project sandbox", form, "Apply") || list.SelectedIndex < 0) return;
        var profile = list.SelectedIndex == 0 ? null : choices[list.SelectedIndex];
        if (project.Sandbox == profile) return;
        var change = await _sandbox.SetScopeAsync(new(_epoch, "project", project.Id, null, profile), view.Token);
        Check(change.Status, change.Message);
    }

    private async Task PlansAsync(LibraryWindow view, ProjectDescriptor project)
    {
        var settings = await _work.ProjectSettingsAsync(new(_epoch, project.Id), view.Token);
        Check(settings.Status, settings.Message);
        if (settings.SharesGlobalConfig) throw new InvalidOperationException("This project shares the global configuration. Change its plans folder in global settings.");
        var folder = new TextBox { Text = settings.Own, PlaceholderText = settings.Inherited ?? "Inherit" };
        if (!await LibraryWindow.AskAsync(view, "Plans folder", Form(Info(project.DisplayName), folder,
            Info($"Enter a project-relative folder. Clear it to inherit {settings.Inherited}.")), "Save")) return;
        var value = string.IsNullOrWhiteSpace(folder.Text) ? null : folder.Text.Trim();
        var saved = await _work.SaveProjectSettingsAsync(new(_epoch, project.Id, value), view.Token);
        Check(saved.Status, saved.Message);
    }

    private static TextBlock Info(string value) => new() { Text = value, TextWrapping = TextWrapping.Wrap };

    private static StackPanel Form(params Control[] controls)
    {
        var panel = new StackPanel { Spacing = 10 };
        foreach (var control in controls) panel.Children.Add(control);
        return panel;
    }

    private static void Check(string status, string? message = null)
    {
        if (status == "ok") return;
        throw new InvalidOperationException(message ?? status switch
        {
            "conflict" => "The project changed elsewhere. Refresh and try again.",
            "not_repository" => "Worktrees require a Git repository.",
            "dirty" => "This checkout has local changes. Commit or stash them first.",
            "unsupported" => "This project is managed by another source and cannot be changed here.",
            "busy" or "used" or "in_use" => "A session is using this checkout.",
            "archived" => "Restore the archived project before opening it.",
            _ => $"The operation could not be completed ({status}).",
        });
    }
}
