using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using CodeAlta.Catalog.Reviews;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Native;

internal sealed partial class WorkspacePane
{
    private void ReviewsClick(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        if (_window.Active._current is not { Project: { } project } tab)
            throw new InvalidOperationException("Open a project to review changes or files.");
        var service = Services.Work(_window.SpaceId).Reviews;
        var checkout = tab.Session?.WorkingDirectory;
        var id = project.Id;
        var dialog = new LibraryWindow($"Reviews · {project.Name}", "No reviews in this checkout. Add a comment to start.", async token =>
        {
            var result = await service.ListAsync(new(_epoch, id, checkout, null, null, true), token);
            Check(result.Status, result.Message);
            var rows = new List<LibraryEntry>();
            if (result.Request is { } pending)
                rows.Add(new(pending.Title ?? "Review requested", pending.Path ?? pending.Target,
                    _ => Task.FromResult("Open the requesting session to answer the review."),
                    new LibraryAction("Open session", view => { view.Finish(pending.SessionId); return Task.CompletedTask; })));
            foreach (var thread in result.Threads)
            {
                var resolved = thread.State == ReviewThreadStates.Resolved;
                var draft = thread.State == ReviewThreadStates.Draft;
                var where = thread.StartLine > 0 ? $" · {thread.StartLine}–{thread.EndLine}" : "";
                var actions = new List<LibraryAction>();
                if (result.ReadOnly is null)
                {
                    actions.Add(new(draft ? "Edit draft" : "Reply", async view =>
                    {
                        var body = CommentBox(draft ? thread.Body : null);
                        if (!await LibraryWindow.AskAsync(view, thread.Path, body, draft ? "Save draft" : "Reply")) return;
                        var saved = draft
                            ? await service.UpdateAsync(new(_epoch, id, checkout, thread.Id, body.Text, null, false), view.Token)
                            : await service.ReplyAsync(new(_epoch, id, checkout, thread.Id, body.Text), view.Token);
                        Check(saved.Status, saved.Message);
                    }));
                    if (!draft) actions.Add(new(resolved ? "Reopen" : "Resolve", async view =>
                    {
                        var update = await service.ResolveAsync(new(_epoch, id, checkout, thread.Id, !resolved), view.Token);
                        Check(update.Status, update.Message);
                    }));
                    actions.Add(new("Submit review", view => SubmitAsync(view, thread.Target, thread.Path)));
                    actions.Add(new("Delete", async view =>
                    {
                        if (!await view.ConfirmAsync($"Delete this thread on {thread.Path}?", "Delete")) return;
                        var response = await service.DeleteAsync(new(_epoch, id, checkout, thread.Id), view.Token);
                        Check(response.Status, response.Message);
                    }));
                }
                rows.Add(new(thread.Path + where, $"{thread.Target} · {thread.State}" + (thread.Outdated ? " · Outdated" : ""),
                    _ => Task.FromResult($"{thread.Body}\n\n```\n{thread.Anchor}\n```\n\n{thread.Suggestion}" +
                        string.Concat(thread.Replies.Select(r => $"\n\n**{r.Author}**\n\n{r.Body}"))), [.. actions]));
            }
            foreach (var round in result.Rounds.Reverse())
                rows.Add(new(round.Path ?? round.Target, $"{round.Verdict.Replace('_', ' ')} · {round.At}",
                    _ => Task.FromResult(round.Overall ?? round.Verdict)));
            return rows;
        });

        dialog.Command("Add comment", async view =>
        {
            var target = TargetChoice(ReviewTargets.File);
            var path = new TextBox { PlaceholderText = "Project-relative file path" };
            var line = new NumericUpDown { Minimum = 0, Maximum = int.MaxValue, Value = 0, FormatString = "0" };
            var body = CommentBox(null);
            var form = new StackPanel { Spacing = 10, Children = { target, path, new TextBlock { Text = "Line in the current file, or 0 for the whole file" }, line, body } };
            if (!await LibraryWindow.AskAsync(view, "Add review comment", form, "Save draft")) return;
            var number = (int)(line.Value ?? 0);
            var result = await service.AddAsync(new(_epoch, id, checkout, (string)target.SelectedItem!, path.Text?.Trim() ?? "",
                ReviewSides.New, number, number, body.Text, null), view.Token);
            Check(result.Status, result.Message);
        });
        dialog.Command("Submit review", view => SubmitAsync(view, ReviewTargets.Changes, null));
        await ShowLibraryAsync(dialog);

        async Task SubmitAsync(LibraryWindow view, string kind, string? file)
        {
            var target = TargetChoice(kind);
            var path = new TextBox { Text = file, PlaceholderText = "Project-relative path for a file review", IsVisible = kind == ReviewTargets.File };
            target.SelectionChanged += (_, _) => path.IsVisible = target.SelectedItem as string == ReviewTargets.File;
            var verdict = new ComboBox { ItemsSource = new[] { "Comment", "Request changes", "Approve" }, SelectedIndex = 0 };
            var overall = CommentBox(null);
            var form = new StackPanel { Spacing = 10, Children = { target, path, verdict, overall,
                new TextBlock { Text = $"Send all draft comments for this target to {tab.Session?.Title ?? "a new session"}.",
                    TextWrapping = TextWrapping.Wrap } } };
            if (!await LibraryWindow.AskAsync(view, "Submit review", form, "Send review")) return;
            var decision = verdict.SelectedIndex switch
            {
                1 => ReviewVerdicts.ChangesRequested, 2 => ReviewVerdicts.Approved, _ => ReviewVerdicts.Commented,
            };
            var sent = await service.SubmitAsync(new(_epoch, id, checkout, (string)target.SelectedItem!,
                path.IsVisible ? path.Text?.Trim() : null, decision, overall.Text, tab.Session?.Id, tab.Session is null), view.Token);
            Check(sent.Status, sent.Message);
            view.Finish(sent.SessionId);
        }

        static ComboBox TargetChoice(string kind) => new()
        {
            ItemsSource = new[] { ReviewTargets.Changes, ReviewTargets.Branch, ReviewTargets.File }, SelectedItem = kind,
        };
        static TextBox CommentBox(string? text) => new()
        {
            Text = text, PlaceholderText = "Review comment", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 110,
        };
    });
}
