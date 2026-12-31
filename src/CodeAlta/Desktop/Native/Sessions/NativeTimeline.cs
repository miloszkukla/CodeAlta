using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Desktop.SessionHosts;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Desktop.Native;

internal sealed record NativeMessage(string Role, string Text);
internal sealed record NativeConversation(IReadOnlyList<NativeMessage> Messages, bool Busy, NativeRequest? Request,
    bool HasEarlier, int QueuedCount);

internal sealed partial class NativeSessions
{
    internal async IAsyncEnumerable<NativeConversation> WatchAsync(string sessionId, [EnumeratorCancellation] CancellationToken token,
        int limit = 100)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        var local = new LocalSessionHost(host);
        var requests = new NativeRequests(local, sessionId);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        await using var updates = host.RuntimeService.Display.ObserveSessionAsync(sessionId, lifetime.Token).GetAsyncEnumerator();

        // Permissions, questions and command failures can arrive without a display event. Reconcile
        // them separately, keeping at most one outstanding wait on each source while tokens stream.
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(350));
        var tick = timer.WaitForNextTickAsync(lifetime.Token).AsTask();
        var next = updates.MoveNextAsync().AsTask();
        var history = new NativeHistory();
        var refresh = true;
        NativeConversation? shown = null;
        OwnedSessionCommandReceipt? receipt = null;
        OwnedSessionCommandResult? result = null;
        RuntimeDisplaySession? display = null;
        NativeRequest? request = null;
        try
        {
            while (true)
            {
                await Task.WhenAny(next, tick).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                var changed = next.IsCompleted;
                if (changed)
                {
                    if (!await next.ConfigureAwait(false)) yield break;
                    var snapshot = updates.Current.Snapshot;
                    if (snapshot.IsClosed) yield break;
                    var previous = display;
                    display = snapshot.Sessions.Length == 0 ? null : snapshot.Sessions[0];
                    refresh |= previous?.Lifecycle != display?.Lifecycle;
                    next = updates.MoveNextAsync().AsTask();
                }
                var busy = host.RuntimeService.IsSessionActivelyRunning(sessionId, out _);
                _sends.TryGetValue(sessionId, out var current);
                var outcome = current?.Completion.IsCompletedSuccessfully == true
                    ? await current.Completion.ConfigureAwait(false) : null;
                if (current is not null && outcome is null) busy = true;
                refresh |= receipt != current || result != outcome || shown?.Busy != busy;
                receipt = current;
                result = outcome;

                if (tick.IsCompleted || shown is null)
                {
                    request = await requests.ReadAsync(token).ConfigureAwait(false);
                    if (tick.IsCompleted)
                    {
                        if (!await tick.ConfigureAwait(false)) yield break;
                        tick = timer.WaitForNextTickAsync(lifetime.Token).AsTask();
                    }
                }
                if (!changed && !refresh && ReferenceEquals(request, shown?.Request)) continue;
                if (refresh)
                {
                    try
                    {
                        history = await history.UpdateAsync(local, sessionId, limit, token).ConfigureAwait(false);
                        refresh = false;
                    }
                    catch (AgentSessionHistoryException ex) when (ex.Code == "history_changed")
                    {
                        // A commit raced a page. Keep the last consistent transcript and retry on the next tick.
                    }
                }
                shown = new(history.MessagesWithLive(display, busy, result), busy, request,
                    history.HasEarlier, display?.QueuedPromptCount ?? 0);
                yield return shown;
            }
        }
        finally
        {
            // An await foreach can end at a yield (switching tabs or loading older messages).
            // Complete any pending MoveNext before disposing the host subscription.
            await lifetime.CancelAsync().ConfigureAwait(false);
            try { await next.ConfigureAwait(false); }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        }
    }
}

/// <summary>One paged transcript. A token replaces only the bounded live tail, never the saved pages.</summary>
internal sealed class NativeHistory
{
    private readonly HashSet<(string? RunId, AgentContentKind Kind, string Id)> _saved = [];
    private ImmutableList<NativeMessage> _messages = [];
    private string? _stamp;

    internal bool HasEarlier { get; private set; }

    internal async Task<NativeHistory> UpdateAsync(ISessionHost reads, string sessionId, int limit, CancellationToken token)
    {
        var tail = await reads.ReadTimelineTailAsync(sessionId, _stamp, token).ConfigureAwait(false);
        if (tail.Page is not { } page) return this;
        var updated = new NativeHistory { _stamp = tail.Stamp };
        var latest = new List<NativeMessage>();
        // Bound both the visible rows and the scan through intervals of non-display records.
        var budget = (limit + 99) / 100 * 8;
        while (true)
        {
            for (var i = page.Entries.Count - 1; i >= 0; i--)
            {
                var item = page.Entries[i].Event;
                if (Message(item) is not { } message) continue;
                if (latest.Count == limit)
                {
                    updated.HasEarlier = true;
                    break;
                }
                if (item is AgentContentCompletedEvent text)
                    updated._saved.Add((text.RunId?.Value, text.Kind, RuntimeDisplayProjection.CompactIdentifier(text.ContentId)));
                latest.Add(message);
            }
            if (updated.HasEarlier || page.Next is null) break;
            if (--budget == 0)
            {
                updated.HasEarlier = true;
                break;
            }
            page = await reads.ReadTimelinePageAsync(sessionId, page.Next, token).ConfigureAwait(false);
        }
        latest.Reverse();
        updated._messages = [.. latest];
        return updated;
    }

    private static string Role(AgentContentKind kind, string? provenance) => kind switch
    {
        AgentContentKind.User => provenance is null or AgentPromptProvenance.UserAnswer or AgentPromptProvenance.UserReview ? "You" : "System",
        AgentContentKind.Assistant or AgentContentKind.Plan or AgentContentKind.ReasoningSummary => "Assistant",
        AgentContentKind.CommandOutput or AgentContentKind.FileChangeOutput or AgentContentKind.ToolOutput => "Tool",
        _ => "System",
    };

    internal static NativeMessage? Message(AgentEvent item)
    {
        switch (item)
        {
            case AgentContentCompletedEvent text when text.Kind != AgentContentKind.Reasoning:
                var content = text.Content;
                if (text.Kind == AgentContentKind.User)
                {
                    content = PromptImageHistory.RemoveAttachmentLines(content, text.Details);
                    var attachments = PromptImageHistory.ReadImages(text.Details).Concat(PromptImageHistory.ReadFiles(text.Details));
                    foreach (var attachment in attachments) content += $"\n[{attachment.Title}]";
                }
                return string.IsNullOrWhiteSpace(content) ? null : new(Role(text.Kind, text.Provenance), content);
            case AgentActivityEvent { Kind: not AgentActivityKind.Turn, Phase: AgentActivityPhase.Completed or AgentActivityPhase.Failed or AgentActivityPhase.Canceled } activity:
                return new("Tool", $"{activity.Name ?? activity.Kind.ToString()} · {activity.Phase}");
            case AgentErrorEvent error:
                return new("System", error.Message);
            default:
                return null;
        }
    }

    internal IReadOnlyList<NativeMessage> MessagesWithLive(RuntimeDisplaySession? live, bool busy, OwnedSessionCommandResult? result)
    {
        var messages = _messages;
        if (busy && live is { } display)
        {
            // The projection retains a tail across consecutive runs. In particular a cancelled
            // stream can leave partial content that has no matching record in the journal.
            var active = display.Lifecycle is { Kind: SessionLifecycleEventKind.RunSubmitted } run ? run.RunId : null;
            bool Current(string? runId) => active is null || runId is null || active == runId;
            foreach (var text in display.Text.OrderBy(t => t.Sequence))
            {
                if (!Current(text.RunId) || text.Kind == AgentContentKind.Reasoning || string.IsNullOrWhiteSpace(text.Text)
                    || _saved.Contains((text.RunId, text.Kind, text.ContentId))) continue;
                messages = messages.Add(new(Role(text.Kind, text.Provenance), text.IsTruncated ? text.Text + "…" : text.Text));
            }
            foreach (var tool in display.ToolActivities)
                if (Current(tool.RunId) && tool.Phase is AgentActivityPhase.Started or AgentActivityPhase.Progressed)
                    messages = messages.Add(new("Tool", $"{tool.Name ?? "Tool"} · Running"));
        }

        if (result is { Outcome: OwnedSessionCommandOutcome.Failed })
            messages = messages.Add(new("System", result.Message ?? $"The turn failed ({result.Code ?? "unknown error"})."));
        else if (result is { RunId: null, Message.Length: > 0 })
            messages = messages.Add(new("System", result.Message));
        else if (result?.Outcome == OwnedSessionCommandOutcome.Cancelled)
            messages = messages.Add(new("System", "Turn stopped."));
        return messages;
    }
}
