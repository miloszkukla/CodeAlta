using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Orchestration.Jobs;

namespace CodeAlta.Desktop.Native;

internal sealed partial class WorkspacePane
{
    private void JobsClick(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        var jobs = _host.RuntimeService.Jobs;
        var dialog = new LibraryWindow("Background jobs", "No jobs in this workspace.", _ =>
        {
            var sessions = _workspace.InSpace(_window.SpaceId).Sessions.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
            return Task.FromResult<IReadOnlyList<LibraryEntry>>(jobs.List().Where(j => sessions.Contains(j.SessionId))
                .OrderByDescending(j => j.StartedAt).Select(job =>
                {
                    List<LibraryAction> actions = [new("Open session", view => { view.Finish(job.SessionId); return Task.CompletedTask; })];
                    if (job.State == SessionJobState.Running)
                        actions.Add(new("Stop job", async view =>
                        {
                            if (await view.ConfirmAsync($"Stop “{job.Label}”?", "Stop job"))
                                await jobs.CancelAsync(job.Id, byUser: true, cancellationToken: view.Token);
                        }));
                    return new LibraryEntry(job.Label, $"{job.State} · {job.StartedAt.LocalDateTime:g}", _ =>
                    {
                        var output = jobs.ReadOutput(job.Id, 32000);
                        return Task.FromResult($"{job.Folder}\n\n```\n{job.Command}\n```\n\nExit code · {job.ExitCode}\n\n" +
                            (output?.Truncated == true ? "Showing the end of the output\n\n" : "") + $"```\n{output?.Text}\n```");
                    }, [.. actions]);
                }).ToList());
        });
        await ShowLibraryAsync(dialog);
    });

    private void WorkflowsClick(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        var service = Services.Work(_window.SpaceId).Workflows;
        var project = _window.Active._current?.Project;
        var history = false;
        var dialog = new LibraryWindow($"Workflows · {project?.Name ?? "Library"}", "No workflows found.", async token =>
        {
            if (history)
            {
                var response = service.Runs(new(_epoch));
                Check(response.Status);
                var sessionIds = _workspace.InSpace(_window.SpaceId).Sessions.Where(s => project is null || s.ProjectId == project.Id)
                    .Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
                return response.Runs.Where(r => sessionIds.Contains(r.SessionId)).Select(run => WorkflowRun(service, run)).ToList();
            }

            var scripts = await service.ScriptsAsync(new(_epoch, project?.Id), token);
            Check(scripts.Status);
            return scripts.Scripts.Select(script =>
            {
                List<LibraryAction> actions = [];
                if (project is not null && script.Problem is null) actions.Add(new("Run in new session", async view =>
                {
                    var args = new TextBox { Text = "{}", AcceptsReturn = true, Height = 140, MaxLength = WorkflowsService.MaximumArgumentsLength };
                    var form = new StackPanel { Spacing = 10, Children = {
                        new TextBlock { Text = $"Run {script.Name} in {project.Name} with the following JSON arguments", TextWrapping = TextWrapping.Wrap }, args } };
                    if (!await LibraryWindow.AskAsync(view, "Run workflow", form, "Run in new session")) return;
                    var result = await service.RunAsync(new(_epoch, script.Name, project.Id, args.Text), view.Token);
                    Check(result.Status, result.Message);
                    view.Finish(result.SessionId);
                }));
                if (script.Scope is "global" or "project") actions.Add(new("Delete script", async view =>
                {
                    if (!await view.ConfirmAsync($"Delete {script.Path}?", "Delete")) return;
                    var deleted = await service.DeleteAsync(new(_epoch, script.Name, script.Scope, project?.Id), view.Token);
                    Check(deleted.Status, deleted.Message);
                }));
                return new LibraryEntry(script.Title ?? script.Name, $"{script.Scope} · {script.Name}", async ct =>
                {
                    var source = await service.SourceAsync(new(_epoch, script.Name, script.Scope, project?.Id), ct);
                    var parameters = string.Join("\n", script.Parameters.Select(p => $"- {p.Name} ({p.Type}) {(p.Required ? "required" : "")} {p.Description}"));
                    return $"{script.Description}\n\n{script.Problem}\n\n{parameters}\n\n```\n{source.Source ?? source.Status}\n```";
                }, [.. actions]);
            }).ToList();
        });
        dialog.Command("Script library", _ => { history = false; return Task.CompletedTask; });
        dialog.Command("Run history", _ => { history = true; return Task.CompletedTask; });
        await ShowLibraryAsync(dialog);
    });

    private LibraryEntry WorkflowRun(WorkflowsService service, WorkflowRunItem run)
    {
        List<LibraryAction> actions = [new("Open session", view => { view.Finish(run.SessionId); return Task.CompletedTask; })];
        if (run.EndedAt is null)
            actions.Add(new("Stop run", async view =>
            {
                if (!await view.ConfirmAsync("Stop this workflow and the sessions it started?", "Stop run")) return;
                var stopped = service.Stop(new(_epoch, run.Id));
                Check(stopped.Status, stopped.Message);
            }));
        else
        {
            foreach (var all in new[] { false, true })
            {
                var label = all ? "Run again" : "Resume";
                actions.Add(new(label, async view =>
                {
                    if (!await view.ConfirmAsync($"{label} in the original session?", label)) return;
                    var result = await service.ResumeAsync(new(_epoch, run.SessionId, run.Id, null, all), view.Token);
                    Check(result.Status, result.Message);
                    view.Finish(run.SessionId);
                }));
            }
            actions.Add(new("Save as script", async view =>
            {
                var name = new TextBox { PlaceholderText = "Script name" };
                if (!await LibraryWindow.AskAsync(view, "Ask the session to save this run as a script", name, "Ask session")) return;
                var result = await service.SaveAsScriptAsync(new(_epoch, run.SessionId, run.Id, name.Text ?? ""), view.Token);
                Check(result.Status, result.Message);
                view.Finish(run.SessionId);
            }));
        }
        return new(run.Title ?? run.Id, $"{run.State} · {run.StartedAt.LocalDateTime:g}", async ct =>
        {
            var detail = await service.RunDetailAsync(new(_epoch, run.Id), ct);
            Check(detail.Status);
            var events = string.Join("\n\n", detail.Records.Select(r => $"**{r.Phase ?? r.Kind}** {r.Text}"));
            return $"{events}\n\n{detail.Result}\n\n```\n{detail.Source}\n```";
        }, [.. actions]);
    }
}
