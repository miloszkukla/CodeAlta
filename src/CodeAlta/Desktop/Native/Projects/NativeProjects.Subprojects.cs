using Avalonia.Controls;
using CodeAlta.Catalog;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Native;

internal sealed partial class NativeProjects
{
    private async Task SubprojectsAsync(LibraryWindow owner, ProjectDescriptor project)
    {
        var dialog = new LibraryWindow($"Subprojects · {project.DisplayName}", "No subprojects declared. Scan the repository or add a path.", async token =>
        {
            var response = await _maps.MapAsync(new(_epoch, project.Id), token);
            Check(response.Status);
            var map = response.Map!;
            var rows = new List<LibraryEntry>();
            foreach (var problem in map.Problems)
                rows.Add(new(problem.Key ?? "Project map", problem.Code, _ => Task.FromResult(problem.Message)));
            foreach (var item in map.Entries)
            {
                var actions = new List<LibraryAction> { new("Edit", view => EditSubprojectAsync(view, project, item)) };
                bool hidden = item.Hidden || item.ProjectId is null;
                if (item.Folder == "ok" && item.ClaimedBy is null) actions.Add(new(hidden ? "Show" : "Hide", async view =>
                {
                    var changed = await _maps.ShowAsync(new(_epoch, project.Id, item.Key, hidden), view.Token);
                    Check(changed.Status, changed.Message);
                }));
                var labels = item.Labels.Count == 0 ? "" : $"\n\nLabels · {string.Join(", ", item.Labels)}";
                rows.Add(new(item.Name ?? item.ProjectName ?? item.Key, $"{(hidden ? "Hidden · " : "")}{item.Path}",
                    _ => Task.FromResult($"{item.Description}\n\n`{item.Path}` · {item.Folder}\n\nWrite scope · {item.Write}{labels}"), [.. actions]));
            }
            foreach (var artifact in map.Installed ?? [])
            {
                rows.Add(new(artifact.Name, artifact.Hidden ? "Hidden artifact" : "Installed artifact",
                    _ => Task.FromResult(artifact.Path), new LibraryAction(artifact.Hidden ? "Show" : "Hide", async view =>
                    {
                        var changed = await _maps.ShowInstalledAsync(new(_epoch, project.Id, artifact.ProjectId, artifact.Hidden), view.Token);
                        Check(changed.Status, changed.Message);
                    })));
            }
            return rows;
        });
        dialog.Command("Add path", view => EditSubprojectAsync(view, project));
        dialog.Command("Scan", async view =>
        {
            var candidates = new LibraryWindow("Discover subprojects", "No undeclared folders found.", async token =>
            {
                var scan = await _maps.ScanAsync(new(_epoch, project.Id, null), token);
                Check(scan.Status, scan.Message);
                return scan.Candidates.Where(c => c.Declared is null).Select(c => new LibraryEntry(c.Key, c.Path,
                    _ => Task.FromResult($"**{c.Path}**\n\n{string.Join(", ", c.Markers)}"),
                    new LibraryAction("Add to project map", add => EditSubprojectAsync(add, project, candidate: c)))).ToArray();
            });
            await candidates.ShowDialog(view);
        });
        await dialog.ShowDialog(owner);
    }

    private async Task EditSubprojectAsync(LibraryWindow view, ProjectDescriptor project,
        SubProjectEntryView? entry = null, SubProjectCandidateView? candidate = null)
    {
        var key = new TextBox { Text = entry?.Key ?? candidate?.Key, PlaceholderText = "Key (optional)", IsReadOnly = entry is not null };
        var path = new TextBox { Text = entry?.Path ?? candidate?.Path, PlaceholderText = "Repository-relative path", IsReadOnly = entry is not null };
        var name = new TextBox { Text = entry?.Name, PlaceholderText = "Display name" };
        var description = new TextBox { Text = entry?.Description, PlaceholderText = "Description" };
        var optional = new CheckBox { Content = "Optional subproject", IsChecked = entry?.Optional == true };
        var form = Form(Info($"This updates .alta/projects.toml in {project.DisplayName}."), key, path, name, description, optional);
        if (!await LibraryWindow.AskAsync(view, entry is null ? "Add subproject" : "Edit subproject", form, "Save")) return;
        var request = new SubProjectsEntryRequest(_epoch, project.Id, key.Text?.Trim(), entry is null ? path.Text?.Trim() : null,
            name.Text?.Trim(), description.Text?.Trim(), null, optional.IsChecked == true, null);
        var change = entry is null ? await _maps.AddAsync(request, view.Token) : await _maps.UpdateAsync(request, view.Token);
        Check(change.Status, change.Message);
    }
}
