using Avalonia.Platform.Storage;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Native;

internal sealed partial class NativeExtensions
{
    internal async Task<IReadOnlyList<LibraryEntry>> SkillsAsync(bool folders, CancellationToken token)
    {
        var result = await _skills.ListAsync(new(_epoch, _project?.Id, _project?.SpaceId), token);
        Check(result.Status);
        var rows = new List<LibraryEntry>();
        Diagnostics(rows, result.Problems, folders ? 0 : result.Omitted);
        if (folders)
        {
            foreach (var folder in result.Folders)
            {
                var row = Note(folder.Path, $"{folder.Scope} · {folder.State}", $"{folder.FullPath ?? folder.Path}\n\n{folder.Skills} skills");
                if (folder.Scope is "Project" or "Global" or "Space")
                    row = row with { Actions = [new("Remove folder…", async window =>
                    {
                        if (!await window.ConfirmAsync($"Stop discovering skills from {folder.Path} in {folder.Scope}? The files will remain on disk.", "Remove")) return;
                        var removed = await _skills.RemoveFolderAsync(new(_epoch, _project?.Id, _project?.SpaceId, folder.Scope, folder.Path), window.Token);
                        Check(removed.Status, removed.Message);
                    })] };
                rows.Add(row);
            }
        }
        else
        {
            rows.AddRange(result.Skills.Select(Skill));
            // Listing uses cached metadata only. Opening a remote SKILL.md must be an explicit action.
            var remote = await _skills.ListMcpAsync(new(_epoch, _project?.Id, _project?.SpaceId), token);
            if (remote.Status != "ok") rows.Add(Note("MCP skills unavailable", "MCP", remote.Status.Replace('_', ' ')));
            foreach (var server in remote.Servers)
            {
                rows.AddRange(server.Skills.Select(McpSkill));
                foreach (var problem in server.Problems) rows.Add(Note(server.Server, "MCP skill discovery", problem));
            }
        }
        return rows;
    }

    private LibraryEntry McpSkill(SkillsMcpEntry skill)
    {
        var request = new SkillsMcpSkillRequest(_epoch, _project?.Id, skill.Server, skill.Uri);
        var actions = new List<LibraryAction>();
        if (skill.DisabledByRepository is null)
        {
            actions.Add(new(Toggle(skill.Enabled) + "…", async view =>
            {
                var scope = Scope();
                if (!await LibraryWindow.AskAsync(view, $"{Toggle(skill.Enabled)} {skill.Name}", Form(Field("MCP policy", scope),
                    Label($"Change this skill from {skill.Server}? The approval required to load its instructions is unchanged.")), "Apply")) return;
                var result = await _skills.SetMcpEnabledAsync(new(_epoch, _project?.Id, scope.SelectedItem as string,
                    skill.Server, skill.Uri, !skill.Enabled) { Name = skill.Name }, view.Token);
                Check(result.Status, result.Message);
            }));
        }
        if (skill.Approval is "approved" or "changed")
        {
            actions.Add(new("Forget approval…", async view =>
            {
                if (!await view.ConfirmAsync($"Require approval again before loading {skill.Name} from {skill.Server}?", "Forget")) return;
                var result = await _skills.ForgetMcpApprovalAsync(request, view.Token);
                Check(result.Status, result.Message);
            }));
        }
        actions.Add(new("Read SKILL.md…", async view =>
        {
            var listing = await _mcp.ListAsync(new(_epoch, _project?.Id), view.Token);
            Check(listing.Status);
            var server = listing.Servers.FirstOrDefault(row => !row.Shadowed && row.Key == skill.Server)
                ?? throw new InvalidOperationException("The selected server is unavailable.");
            if (!await TrustAsync(view, server, "Read skill")) return;
            var result = await _skills.McpContentAsync(request, view.Token);
            Check(result.Status, result.Message);
            var title = result.Verified ? "Verified skill content" : "Unverified skill content";
            await LibraryWindow.AskAsync(view, title, Form(Label(skill.Uri), Label(result.Content ?? ""),
                Label(result.Truncated ? "Preview truncated." : "")), "Close");
        }));
        var detail = new List<string> { skill.Description, skill.Uri, $"Approval · {skill.Approval.Replace('_', ' ')}" };
        if (skill.NamedLikeLocal) detail.Add("A local skill uses this name.");
        if (skill.DisabledByRepository is not null) detail.Add($"Disabled by {skill.DisabledByRepository}");
        detail.AddRange(skill.Files.Select(file => $"{file.Path} · {file.Size} bytes"));
        return new(skill.Name, $"MCP · {skill.Server} · {State(skill.Enabled)}", _ => Task.FromResult(string.Join("\n\n", detail)), [.. actions]);
    }

    private async Task AddFolderAsync(LibraryWindow view)
    {
        var picked = await view.StorageProvider.OpenFolderPickerAsync(new() { Title = "Add a folder of skills" });
        if (picked.FirstOrDefault()?.TryGetLocalPath() is not { } path) return;
        var scope = Scope(space: true);
        if (!await LibraryWindow.AskAsync(view, "Add skill folder", Form(Label(path), Field("Scope", scope),
            Label("Skills in this folder can supply instructions to the model. Only add folders you trust.")), "Add")) return;
        var result = await _skills.AddFolderAsync(new(_epoch, _project?.Id, _project?.SpaceId, scope.SelectedItem as string, path), view.Token);
        Check(result.Status, result.Message);
    }

    private LibraryEntry Skill(SkillsEntry skill)
    {
        var request = new SkillsDetailRequest(_epoch, _project?.Id, skill.Name, skill.Source, skill.Id, _project?.SpaceId);
        LibraryAction Switch(string scope, bool enabled) => new($"{Toggle(enabled)} · {scope}", async view =>
        {
            if (!enabled && !await view.ConfirmAsync($"Allow skills named /{skill.Name} in {scope}? Skills may provide instructions to the model.", "Enable")) return;
            var result = await _skills.SetEnabledAsync(new(_epoch, _project?.Id, scope, skill.Name, !enabled), view.Token);
            Check(result.Status, result.Message);
        });

        var actions = new List<LibraryAction>();
        // Name-based changes on a shadowed copy would affect the winning source.
        if (!skill.Shadowed && skill.Scope != "Inherited" && skill.Name.Length <= 64 &&
            skill.Name.Split('-', '.').All(part => part.Length > 0 && part.All(char.IsLetterOrDigit)))
        {
            actions.Add(Switch("Global", skill.EnabledGlobal));
            if (_project is not null && !skill.DisabledByRepository) actions.Add(Switch("Project", skill.EnabledProject));
        }
        if (skill.Scope != "Inherited" && skill.Source is ("UserAlta" or "ProjectAlta" or "UserCommon" or "ProjectCommon") && skill.Folder is not null)
        {
            actions.Add(new("Move to trash…", async view =>
            {
                if (!await view.ConfirmAsync($"Move the entire skill folder to the trash?\n\n{skill.Path}", "Move to trash")) return;
                var result = await _skills.DeleteAsync(request, view.Token);
                Check(result.Status, result.Message);
            }));
        }
        var state = !skill.Valid ? "Invalid" : skill.Shadowed ? "Shadowed" : State(skill.Enabled);
        return new($"/{skill.Name}  ·  {skill.Title}", $"{state} · {skill.Scope} · {skill.Source}", async token =>
        {
            var result = await _skills.DetailAsync(request, token);
            Check(result.Status);
            var info = new List<string> { skill.Description, result.SkillFilePath ?? skill.Source };
            if (skill.DisabledByRepository) info.Add("Disabled by the repository.");
            if (!skill.Trusted) info.Add("Untrusted source.");
            if (result.Linked) info.Add("Linked skill. Manage it in its original folder.");
            if (result.ShadowedBy is not null) info.Add($"Shadowed by {result.ShadowedBy}");
            info.AddRange(result.Diagnostics.Select(d => $"{d.Severity} · {d.Message}"));
            if (result.RelatedFiles.Count > 0) info.Add("Related files\n\n" + string.Join("\n", result.RelatedFiles.Select(file => $"- {file.Path}")));
            if (result.Content is { } content) info.Add(content);
            if (result.ContentTruncated) info.Add("Preview truncated.");
            return string.Join("\n\n", info);
        }, [.. actions]);
    }
}
