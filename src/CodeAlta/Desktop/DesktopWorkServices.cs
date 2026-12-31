using CodeAlta.Catalog.Reviews;
using CodeAlta.Catalog.WorkItems;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Desktop.WorkItems;
using CodeAlta.LiveTool;
using CodeAlta.Orchestration.Hosting;

namespace CodeAlta.Desktop;

/// <summary>Both desktop shells send review and workflow prompts with the same provenance and queuing rules.</summary>
internal static class DesktopWorkServices
{
    internal static LocalSearchService Search(CodeAltaHost host, CodeAlta.Desktop.Search.DesktopSearch search, string epoch) =>
        new LocalSearchService(search,
            async (spaceId, token) => await host.RuntimeService.GetSpaceFilterAsync(spaceId, null, token).ConfigureAwait(false),
            async (spaceId, token) => (await host.ProjectCatalog.LoadAsync(token).ConfigureAwait(false))
                .Where(project => project.Spaces.Contains(spaceId, StringComparer.Ordinal)).Select(static project => project.Id).ToHashSet(StringComparer.OrdinalIgnoreCase),
            new CodeAlta.Catalog.Bookmarks.SessionJournalBookmarks(host.SessionViewCatalog.JournalStore.CreateSessionStore()), epoch);

    internal static ReviewsService Reviews(CodeAltaHost host, ReviewService reviews, AltaCommandDispatcher altaCommands,
        WorkItemService workItems, ISessionStarter sessionStarter, string epoch) =>
        new ReviewsService(reviews, host.ProjectCatalog, host.Commands.Asks, async (sessionId, text, token) =>
        {
            // A round of the review of the user: the session records it as such, sent or queued.
            var sent = await altaCommands.InvokeAsync(["session", "send", sessionId, "--stdin", "--queue-if-busy"], stdin: text,
                caller: AltaCallerIdentity.Host with { PromptProvenance = CodeAlta.Agent.AgentPromptProvenance.UserReview }, cancellationToken: token).ConfigureAwait(false);
            return sent.ExitCode == 0 ? null : FirstLine(sent.Stderr.Length > 0 ? sent.Stderr : sent.Stdout);
        }, sessionStarter, epoch, project => workItems.GetPlansFolder(project));

    internal static WorkflowsService Workflows(CodeAltaHost host, AltaCommandDispatcher altaCommands,
        ISessionStarter sessionStarter, string epoch, Func<string?> shownSpace) =>
        new WorkflowsService(host.CodeModeScripts, host.CodeModeRuns, host.ProjectCatalog, sessionStarter, async (sessionId, text, token) =>
        {
            // The answer comes once the prompt is accepted, not when the turn it starts ends; a session at work gets it queued.
            var admission = host.Commands.AdmitSend(new CodeAlta.Orchestration.Runtime.OwnedTextSendRequest("workflow-save:" + Guid.NewGuid().ToString("N"), sessionId, text),
                CancellationToken.None);
            if (admission.Kind is CodeAlta.Orchestration.Runtime.OwnedSessionCommandAdmissionKind.Accepted or CodeAlta.Orchestration.Runtime.OwnedSessionCommandAdmissionKind.Replay)
                return null;
            if (admission.Kind is not CodeAlta.Orchestration.Runtime.OwnedSessionCommandAdmissionKind.Busy)
                return $"The prompt was not accepted ({admission.Kind.ToString().ToLowerInvariant()}).";
            var queued = await altaCommands.InvokeAsync(["session", "send", sessionId, "--stdin", "--queue-if-busy"], stdin: text,
                caller: AltaCallerIdentity.Host, cancellationToken: token).ConfigureAwait(false);
            return queued.ExitCode == 0 ? null : FirstLine(queued.Stderr.Length > 0 ? queued.Stderr : queued.Stdout);
        }, epoch, (project, token) => host.RuntimeService.GetSpaceFilterAsync(shownSpace(), project, token))
        {
            // The tab of a run reads the journal of its session once for both its workflow records and its nested tool calls.
            ReadHistory = async (sessionId, token) =>
                await host.RuntimeService.TryGetResumableSessionAsync(sessionId, token).ConfigureAwait(false) is { } session
                    ? await host.RuntimeService.TryReadStoredHistoryAsync(session, token).ConfigureAwait(false)
                    : null,
        };

    // What an alta command that failed said: the message of its first error record, else its first line.
    internal static string FirstLine(string output)
    {
        var line = output.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "The prompt was not sent.";
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(line);
            if (document.RootElement.TryGetProperty("message", out var message) && message.GetString() is { Length: > 0 } text) line = text;
        }
        catch (System.Text.Json.JsonException)
        {
            // Not a record: the line as it is.
        }

        return line.Length <= 300 ? line : line[..300];
    }
}
