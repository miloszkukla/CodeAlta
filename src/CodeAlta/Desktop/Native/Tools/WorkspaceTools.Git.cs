using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using CodeAlta.Agent.Diffing;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Native;

internal sealed record GitEntry(ProjectGitChange Change)
{
    public string Path => Change.Path;
    public string Summary => Change.Binary ? $"{Change.Status} · binary"
        : $"{Change.Status}   +{Change.Insertions ?? 0}  −{Change.Deletions ?? 0}";

    // A rename commits both the deletion at the old name and the addition at the new one.
    internal static string[] Paths(IEnumerable<GitEntry> selected)
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in selected)
        {
            if (item.Change.OriginalPath is { } original && item.Change.Status == "renamed") paths.Add(original);
            paths.Add(item.Path);
        }
        return [.. paths];
    }

    internal string Diff(ProjectGitFileResponse file)
    {
        if (file.Status != "ok") return $"Could not load {Path} ({file.Status}).";
        if (file.OriginalState is not ("text" or "absent") || file.ModifiedState is not ("text" or "absent"))
            return $"Diff unavailable ({file.OriginalState} → {file.ModifiedState}).";

        var before = file.Original ?? "";
        var after = file.Modified ?? "";
        // Keep a pathological generated file from consuming the window or the diff engine.
        if (before.AsSpan().Count('\n') + after.AsSpan().Count('\n') > 20000)
            return "This change is too large to display.";
        var diff = UnifiedDiffBuilder.CreateUnifiedDiff(before, after,
            file.OriginalState == "absent" ? "/dev/null" : $"a/{Change.OriginalPath ?? Path}",
            file.ModifiedState == "absent" ? "/dev/null" : $"b/{Path}");
        return diff.Length > 0 ? diff : "No text changes.";
    }
}

internal sealed partial class WorkspaceTools
{
    private sealed record GitComparison(string Label, string Kind, string? Commit = null)
    {
        public override string ToString() => Label;
    }

    private bool _committing;
    private Task _commitOperation = Task.CompletedTask;
    private string? _reviewRoot;

    private void InitializeGit()
    {
        RefreshGit.Click += (_, _) => ShowHistory();
        Comparison.SelectionChanged += (_, _) =>
        {
            if (Comparison.SelectedItem is GitComparison selected) ShowChanges(selected);
        };
        Changes.SelectionChanged += (_, e) =>
        {
            UpdateCommit();
            _selection.Cancel();
            RenderPatch(Patch, null);
            var selected = e.AddedItems.OfType<GitEntry>().LastOrDefault() ?? Changes.SelectedItem as GitEntry;
            if (selected is null || Comparison.SelectedItem is not GitComparison compare || _reviewRoot is not { } root) return;
            _ = _selection.RunAsync(GitStatus, async token =>
            {
                var response = await _git.FileAsync(new(_epoch, _projectId, compare.Kind, selected.Path, compare.Commit, root), token);
                token.ThrowIfCancellationRequested();
                var diff = await Task.Run(() => selected.Diff(response), token);
                token.ThrowIfCancellationRequested();
                RenderPatch(Patch, diff);
                PatchScroll.Offset = default;
            });
        };
        CommitMessage.TextChanging += (_, _) => UpdateCommit();
        Commit.Click += async (_, _) => await (_commitOperation = CommitAsync());
    }

    private void ShowHistory()
    {
        _selection.Cancel();
        Comparison.ItemsSource = Changes.ItemsSource = null;
        CommitBar.IsVisible = false;
        GitStatus.Text = "Reading repository…";
        _reviewRoot = null;
        Branch.Text = null;
        RenderPatch(Patch, null);
        _ = _listing.RunAsync(GitStatus, async token =>
        {
            var history = await _git.CommitsAsync(new(_epoch, _projectId, 50, null, _worktree), token);
            token.ThrowIfCancellationRequested();
            if (history.Status == "not_repository")
            {
                GitStatus.Text = "This project is outside a Git repository.";
                return;
            }
            var options = new List<GitComparison>
            {
                new("Working tree", ProjectGitService.HeadComparison),
                new("Branch changes", ProjectGitService.BranchComparison),
            };
            foreach (var commit in history.Commits ?? [])
                options.Add(new($"{commit.ShortId}   {commit.Subject} · {commit.Author}", ProjectGitService.CommitComparison, commit.Id));
            Comparison.ItemsSource = options;
            Comparison.SelectedIndex = 0;
        });
    }

    private void ShowChanges(GitComparison compare)
    {
        _selection.Cancel();
        _reviewRoot = null;
        Branch.Text = null;
        RenderPatch(Patch, null);
        Changes.ItemsSource = null;
        CommitBar.IsVisible = compare.Kind == ProjectGitService.HeadComparison;
        UpdateCommit();
        _ = _listing.RunAsync(GitStatus, async token =>
        {
            GitStatus.Text = "Reading changes…";
            var diff = await _git.ChangesAsync(new(_epoch, _projectId, compare.Kind, null, compare.Commit, _worktree), token);
            token.ThrowIfCancellationRequested();
            if (diff.Status != "ok") { GitStatus.Text = $"Cannot read changes ({diff.Status})."; return; }
            // A folder may contain several repositories. The default may change if another
            // checkout becomes dirty between listing changes and committing the selected paths.
            _reviewRoot = diff.Root;
            Branch.Text = diff.Detached ? "Detached HEAD" : diff.Branch;
            if (diff.Repositories is { Length: > 0 } && diff.Root is { } root)
                Branch.Text = $"{Path.GetFileName(root)} · {Branch.Text}";
            var entries = diff.Files?.Select(file => new GitEntry(file)).ToArray() ?? [];
            Changes.ItemsSource = entries;
            GitStatus.Text = entries.Length == 0 ? "No changes."
                : $"{FileCount(entries.Length)}   +{diff.Insertions}  −{diff.Deletions}" + (diff.Truncated ? " (truncated)" : "");
            if (entries.Length > 0) Changes.SelectedIndex = 0;
        });
    }

    private static string FileCount(int count) => count == 1 ? "1 file" : $"{count} files";

    internal static void RenderPatch(SelectableTextBlock target, string? patch)
    {
        target.Inlines!.Clear();
        target.Text = null;
        // A big patch stays selectable without creating thousands of controls on the UI thread.
        if (patch is null || !patch.StartsWith("--- ", StringComparison.Ordinal) ||
            patch.Length > 128 * 1024 || patch.AsSpan().Count('\n') > 1000)
        {
            target.Text = patch;
            return;
        }

        var added = Brush.Parse("#88DFAB");
        var removed = Brush.Parse("#FFA2B5");
        var hunk = Brush.Parse("#96B5E5");
        var header = Brush.Parse("#B6BFCE");
        int start = 0, row = 0;
        while (start < patch.Length)
        {
            var next = patch.IndexOf('\n', start);
            var end = next < 0 ? patch.Length : next + 1;
            var line = patch[start..end];
            var color = row < 2 ? header : line[0] switch
            {
                '+' => added,
                '-' => removed,
                '@' => hunk,
                _ => target.Foreground,
            };
            target.Inlines!.Add(new Run(line) { Foreground = color });
            row++;
            start = end;
        }
    }

    private void UpdateCommit()
    {
        int count = Changes.SelectedItems?.Count ?? 0;
        Commit.IsEnabled = !_committing && _reviewRoot is not null && count > 0 && !string.IsNullOrWhiteSpace(CommitMessage.Text);
        Commit.Content = count > 0 ? $"Commit selected ({count})" : "Commit selected";
    }

    private async Task CommitAsync()
    {
        if (_committing || _reviewRoot is not { } root || Changes.SelectedItems is not { Count: > 0 } selected ||
            Comparison.SelectedItem is not GitComparison { Kind: ProjectGitService.HeadComparison }) return;
        var scope = _fileScope;
        var message = CommitMessage.Text;
        var paths = GitEntry.Paths(selected.Cast<GitEntry>());
        _committing = true;
        UpdateCommit();
        try
        {
            GitStatus.Text = "Committing…";
            var result = await _git.CommitChangesAsync(new(_epoch, _projectId, root, message, paths), _lifetime.Token);
            if (_fileScope != scope || _lifetime.IsCancellationRequested) return;
            if (result.Status != "ok")
            {
                // Hook output can include credentials. Show only the service's known outcome.
                GitStatus.Text = result.Status switch
                {
                    "no_identity" => "Set your Git user.name and user.email before committing.",
                    "authentication" => "Git authentication failed. Check your credential helper.",
                    "conflicts" => "Resolve merge conflicts before committing.",
                    "in_use" => "A session is using this checkout. Wait for it to finish.",
                    "changed" or "nothing" => "The files have changed. Refresh and review them again.",
                    _ => $"Commit failed ({result.Status}).",
                };
                return;
            }
            if (CommitMessage.Text == message) CommitMessage.Text = null;
            if (Tools.SelectedIndex == 1) ShowHistory();
        }
        catch (Exception) { GitStatus.Text = "Could not commit these files."; }
        finally
        {
            _committing = false;
            UpdateCommit();
        }
    }
}
