using Avalonia.Controls;
using Avalonia.Layout;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Worktrees;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Native;

internal sealed partial class NativeProjects
{
    private async Task WorktreesAsync(LibraryWindow owner, ProjectDescriptor project)
    {
        var dialog = new LibraryWindow($"Worktrees · {project.DisplayName}", "No worktrees found.", async token =>
        {
            var inventory = await _worktrees.InventoryAsync(new(_epoch, project.Id), token);
            Check(inventory.Status);
            return inventory.Worktrees.Select(tree => WorktreeRow(project, tree, inventory.SessionsKnown)).ToArray();
        });
        dialog.Command("New worktree", view => CreateWorktreeAsync(view, project));
        dialog.Command("Location", WorktreeLocationAsync);
        await dialog.ShowDialog(owner);
    }

    private LibraryEntry WorktreeRow(ProjectDescriptor project, WorktreeInventoryItem tree, bool known)
    {
        var actions = new List<LibraryAction>();
        if (!tree.Missing)
        {
            actions.Add(new("Open folder", async view =>
            {
                var response = await _worktrees.OpenExternalAsync(new(_epoch, project.Id, tree.Path, "explorer"), view.Token);
                Check(response.Status, response.Message);
            }));
            if (_session is { } session && session.ProjectId == project.Id && session.WorkingDirectory != tree.Folder && !tree.Locked)
                actions.Add(new("Use for current chat", async view =>
                {
                    if (!await view.ConfirmAsync($"Continue “{session.Title}” in this checkout?\n\n{tree.Folder}\n\nFiles and open terminals stay in their original folders.", "Switch checkout")) return;
                    var changed = await _workspace.SwitchSessionFolderAsync(new(_epoch, session.Id, project.Id, project.ProjectPath,
                        tree.Project ? "project" : "worktree", tree.Project ? null : tree.Folder, null), view.Token);
                    if (changed.Status != "unchanged") Check(changed.Status, changed.Message);
                    _session = session with { WorkingDirectory = changed.WorktreePath ?? project.ProjectPath };
                    if (changed.Warnings.Count > 0) await view.ConfirmAsync(string.Join("\n", changed.Warnings), "OK");
                }));
            if (!tree.Busy && !tree.Locked)
                actions.Add(new("Switch branch", view => SwitchAsync(view, project, tree)));
        }
        if (CanRemove(tree, known)) actions.Add(new("Remove worktree", async view =>
        {
            var description = tree.Missing ? "Remove this missing worktree from Git’s list?" : "Remove this worktree and its checkout folder?";
            if (!await view.ConfirmAsync($"{description}\n\n{tree.Path}\n\nThe branch will be kept. Git will refuse uncommitted changes.", "Remove")) return;
            var response = await _worktrees.RemoveManyAsync(new(_epoch, project.Id, [tree.Path], KeepUsed: true), view.Token);
            Check(response.Status);
            var outcome = response.Results.Single();
            Check(outcome.Status, outcome.Message);
        }));

        var state = tree.Missing ? "Missing" : tree.Locked ? "Locked" : tree.Busy ? "In use" :
            tree.Project ? "Project checkout" : tree.Main ? "Main checkout" : "Worktree";
        var sessions = known ? $"Sessions · {tree.SessionCount}" : "Session history unavailable";
        var detail = string.Join("\n", tree.Sessions.Select(s => $"- {s.Title} · {(s.Running ? "running" : s.UpdatedAt.LocalDateTime.ToString("g"))}"));
        return new(tree.Branch ?? tree.Name, $"{state} · {tree.Name}",
            _ => Task.FromResult($"**{state}** · {tree.Head}\n\n`{tree.Path}`\n\n{sessions}\n\n{detail}"), [.. actions]);
    }

    internal static bool CanRemove(WorktreeInventoryItem tree, bool sessionsKnown) =>
        sessionsKnown && !tree.Main && !tree.Project && !tree.Busy && !tree.Locked && tree.SessionCount == 0 && tree.Protection is null;

    private async Task CreateWorktreeAsync(LibraryWindow view, ProjectDescriptor project)
    {
        var listed = await _worktrees.ListAsync(new(_epoch, project.Id), view.Token);
        Check(listed.Status);
        var existing = new CheckBox { Content = "Check out an existing local branch" };
        var name = new TextBox { PlaceholderText = "Branch name" };
        var start = new TextBox { PlaceholderText = "Base branch (optional)" };
        existing.IsCheckedChanged += (_, _) => start.IsVisible = existing.IsChecked != true;
        var form = Form(Info($"Repository · {project.ProjectPath}"), existing, name, start,
            Info($"Worktrees folder · {listed.NewFolder}\nConfigured worktree setup hooks may run."));
        if (!await LibraryWindow.AskAsync(view, "New worktree", form, "Create")) return;
        var branch = name.Text?.Trim() ?? "";
        if (!GitWorktreeService.IsReferenceName(branch)) throw new InvalidOperationException("Enter a valid branch name.");
        var basis = existing.IsChecked == true || string.IsNullOrWhiteSpace(start.Text) ? null : start.Text.Trim();
        var made = await _worktrees.CreateAsync(new(_epoch, project.Id, branch, existing.IsChecked == true, basis), view.Token);
        Check(made.Status, made.Message);
        if (!string.IsNullOrWhiteSpace(made.Message)) await view.ConfirmAsync(made.Message, "OK");
    }

    private async Task SwitchAsync(LibraryWindow view, ProjectDescriptor project, WorktreeInventoryItem tree)
    {
        var response = await _worktrees.BranchesAsync(new(_epoch, project.Id, tree.Path), view.Token);
        Check(response.Status);
        if (response.Busy) Check("busy");
        var available = response.Branches.Where(b => !b.Current && !b.Remote && b.Worktree is null).Select(b => b.Name).ToArray();
        var list = new ComboBox { ItemsSource = available, HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = "Choose a local branch" };
        var create = new CheckBox { Content = "Create a branch from this checkout" };
        var name = new TextBox { IsVisible = false, PlaceholderText = "New branch name" };
        create.IsCheckedChanged += (_, _) =>
        {
            name.IsVisible = create.IsChecked == true;
            list.IsVisible = !name.IsVisible;
        };
        var form = Form(Info($"Current checkout · {tree.Branch ?? tree.Head}\n{tree.Path}"), create, list, name,
            Info("This changes the files in the selected checkout. Save any edits first."));
        if (!await LibraryWindow.AskAsync(view, "Switch branch", form, "Switch")) return;
        var branch = create.IsChecked == true ? name.Text?.Trim() : list.SelectedItem as string;
        if (!GitWorktreeService.IsReferenceName(branch)) throw new InvalidOperationException("Choose a branch or enter a new name.");
        var result = await _worktrees.SwitchAsync(new(_epoch, project.Id, tree.Path, branch, create.IsChecked == true), view.Token);
        Check(result.Status, result.Message);
    }

    private async Task WorktreeLocationAsync(LibraryWindow view)
    {
        var settings = await _worktrees.SettingsAsync(new(_epoch), view.Token);
        Check(settings.Status);
        string[] names = [WorktreeSettings.GlobalName, WorktreeSettings.ProjectName, WorktreeSettings.CustomName];
        var location = new ComboBox
        {
            ItemsSource = new[] { "Global folder", "Inside each project", "Custom folder" },
            SelectedIndex = Array.IndexOf(names, settings.Location),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var folder = new TextBox { Text = settings.Folder, PlaceholderText = "Absolute folder path", IsVisible = location.SelectedIndex == 2 };
        location.SelectionChanged += (_, _) => folder.IsVisible = location.SelectedIndex == 2;
        var form = Form(Info("Applies to new worktrees across all projects. Existing checkouts stay where they are."),
            location, folder, Info($"Global folder · {settings.GlobalFolder}"));
        if (!await LibraryWindow.AskAsync(view, "Worktree location", form, "Save") || location.SelectedIndex < 0) return;
        var path = location.SelectedIndex == 2 ? folder.Text?.Trim() : settings.Folder;
        var result = await _worktrees.SaveSettingsAsync(new(_epoch, names[location.SelectedIndex], path), view.Token);
        Check(result.Status);
    }
}
