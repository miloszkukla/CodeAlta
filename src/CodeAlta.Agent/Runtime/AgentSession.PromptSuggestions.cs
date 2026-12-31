using System.Text.Json;
using XenoAtom.Logging;

namespace CodeAlta.Agent.Runtime;

public sealed partial class AgentSession
{
    // Admission and disposal invalidate the previous request under _stateGate.
    private PendingPrediction? _prediction;

    private sealed class PendingPrediction
    {
        internal CancellationTokenSource Source { get; } = new(TimeSpan.FromSeconds(60));
        internal Task Cancellation { get; set; } = Task.CompletedTask;
    }

    private AgentPromptSuggestionStrategy? SuggestionStrategy()
    {
        if (!_promptSuggestions) return null;
        if (_options.PromptSuggestionStrategy is { } select) return select();
        return !string.IsNullOrWhiteSpace(_options.PromptSuggestionInstructions) && (_options.PromptSuggestionsEnabled?.Invoke() ?? true)
            ? new AgentPromptSuggestionStrategy.Inline(_options.PromptSuggestionInstructions)
            : null;
    }

    // Never run provider callbacks on the thread admitting the next run. The worker joins them before disposal.
    private void CancelPrediction()
    {
        if (_prediction is not { } pending) return;
        _prediction = null;
        pending.Cancellation = pending.Source.CancelAsync();
    }

    // A completed content event can be a partial answer, or the prompt of a run that subsequently
    // failed. Require the terminal idle record and qualify the entire exchange, including steers.
    internal static IReadOnlyList<AgentContentCompletedEvent> PredictionHistory(IReadOnlyList<AgentEvent> history,
        AgentRunId runId, bool usesProviderThread = false)
    {
        var start = Math.Max(0, history.Count - 4096);
        HashSet<AgentRunId> completed = [];
        HashSet<AgentRunId> excluded = [];
        // A provider fork cannot omit individual exchanges. If a restricted turn is in its history,
        // skip the fork instead of submitting a modified transcript to another request.
        for (var i = history.Count - 1; i >= (usesProviderThread ? 0 : start); i--)
        {
            var item = history[i];
            if (item.RunId is not { } id) continue;
            if (item is AgentSessionUpdateEvent { Kind: AgentSessionUpdateKind.Idle, IsLocalCommand: false, IsIncompleteTurn: false })
                completed.Add(id);
            else if (item is AgentErrorEvent
                || item is AgentSessionUpdateEvent { Kind: AgentSessionUpdateKind.Idle }
                || item is AgentContentCompletedEvent { Kind: AgentContentKind.User, ParentActivityId: null } user
                    && (!completed.Contains(id) || !PredictionEligibilityPolicy.IsHumanInput(user)
                        || user.Content.StartsWith("[CodeAlta peer-agent message]", StringComparison.Ordinal)))
            {
                if (usesProviderThread || id == runId) return [];
                excluded.Add(id);
            }
        }

        List<AgentContentCompletedEvent> messages = [];
        AgentRunId? lastAnswer = null;
        for (var i = history.Count - 1; i >= start && messages.Count < 12; i--)
        {
            if (history[i] is not AgentContentCompletedEvent { Kind: AgentContentKind.User or AgentContentKind.Assistant,
                ParentActivityId: null, RunId: { } id } message || !completed.Contains(id) || excluded.Contains(id)
                || string.IsNullOrWhiteSpace(message.Content)) continue;
            if (message.Kind == AgentContentKind.Assistant)
            {
                if (lastAnswer == id) continue;
                lastAnswer = id;
            }
            else if (id != lastAnswer) continue;
            messages.Add(message);
        }
        if (messages.FirstOrDefault()?.RunId != runId || !messages.Any(m => m.RunId == runId && m.Kind == AgentContentKind.User)) return [];
        messages.Reverse();
        return messages;
    }

    // A previous request may report usage after this turn becomes idle. Only those records
    // are transparent. A durable claim, another turn or a transfer consumes the opportunity.
    internal static AgentSessionUpdateEvent? DeferredTurn(IReadOnlyList<AgentEvent> history)
    {
        for (var i = history.Count - 1; i >= 0; i--)
        {
            if (history[i] is AgentSessionUpdateEvent
                { RunId: null, Kind: AgentSessionUpdateKind.UsageUpdated, Usage.IsStandalonePrediction: true }) continue;
            return history[i] as AgentSessionUpdateEvent;
        }
        return null;
    }

    internal static AgentRawEvent PredictionClaim(AgentSessionUpdateEvent idle)
        => new(idle.ProviderId, idle.SessionId, DateTimeOffset.UtcNow, "local.predictionClaim", JsonElement.Parse("{}"), idle.RunId);

    // The attachment owns both its journal and the compaction offsets derived from its in-memory history.
    internal async Task<AgentRunId?> PredictOnOpenAsync(AgentRunId? expectedRun, CancellationToken token)
    {
        await _stateGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_disposed || _activeRun is not null || _prediction is not null || _summary.PromptSuggestion is not null
                || _options.ProviderBoundary?.IsConfidential == true || _state.ProviderBranch is not null
                || SuggestionStrategy() is not AgentPromptSuggestionStrategy.Separate strategy) return null;
            AgentSessionUpdateEvent? idle;
            lock (_historyGate) idle = DeferredTurn(_history);
            if (idle is not { Kind: AgentSessionUpdateKind.Idle, RunId: { } runId, DeferredPrediction: { } source }
                || expectedRun is not null && runId != expectedRun || idle.SessionId != SessionId || idle.ProviderId != ProviderId
                || source.ProviderTransferEventOffset != _state.ProviderTransferEventOffset) return null;
            var claim = PredictionClaim(idle);
            await _store.AppendEventsAsync(_protocolFamily, _providerKey, SessionId, [claim], token).ConfigureAwait(false);
            AddToHistory([claim]);
            if (strategy.Eligibility.SampleOnOpen()) StartPredictionLocked(strategy, runId, source);
            return runId;
        }
        finally { _stateGate.Release(); }
    }

    private async Task StartPredictionAsync(AgentPromptSuggestionStrategy.Separate strategy, AgentRunId runId, AgentDeferredPrediction source)
    {
        await _stateGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed || _options.ProviderBoundary?.IsConfidential == true) return;
            StartPredictionLocked(strategy, runId, source);
        }
        finally { _stateGate.Release(); }
    }

    private void StartPredictionLocked(AgentPromptSuggestionStrategy.Separate strategy, AgentRunId runId, AgentDeferredPrediction source)
    {
        if (strategy.UsesProviderThread && _turnExecutor is not IAgentProviderThreadSampling) return;
        IReadOnlyList<AgentContentCompletedEvent> messages;
        lock (_historyGate) messages = PredictionHistory(_history, runId, strategy.UsesProviderThread);
        if (messages.Count == 0) return;
        OperationUse operation;
        try { operation = EnterOperation(); }
        catch (ObjectDisposedException) { return; }
        var pending = _prediction = new PendingPrediction();
        var input = new AgentPredictionInput(runId, source.Model, _summary.ExecutionDirectory ?? _options.WorkingDirectory ?? string.Empty,
            _state, messages, source.SessionModel, source.ReportedModel)
        {
            ThreadSampler = strategy.UsesProviderThread ? _turnExecutor as IAgentProviderThreadSampling : null,
        };
        _ = PredictAsync(pending, operation, strategy, input);
    }

    private async Task PredictAsync(PendingPrediction pending, OperationUse operation, AgentPromptSuggestionStrategy.Separate strategy,
        AgentPredictionInput input)
    {
        using (operation)
        using (pending.Source)
        {
            // Even a synchronous executor must run outside the foreground turn and the session gate.
            await Task.Yield();
            try
            {
                var runId = input.RunId;
                var cancellationToken = pending.Source.Token;
                bool IsCurrent() => !_disposed && !cancellationToken.IsCancellationRequested
                    && _options.BuiltInToolRouter?.IsSandboxed != true && _options.ProviderBoundary?.IsConfidential != true
                    && !string.Equals(PermissionMode, "plan", StringComparison.OrdinalIgnoreCase) && SuggestionStrategy() == strategy;
                if (!IsCurrent()) return;
                var result = await strategy.PredictAsync(input, IsCurrent, cancellationToken).ConfigureAwait(false);
                async Task PublishAsync()
                {
                    // The settings or provider registration can change while this completion waits on the actor.
                    if (result.Suggestion is { } text && IsCurrent() && SecretMasker?.Contains(text) != true)
                        await PublishPromptSuggestionAsync(text, runId, cancellationToken).ConfigureAwait(false);
                }

                Func<Task>? recordUsage = result.UsageEvent(ProviderId, SessionId) is { } usage
                    ? () => RecordPredictionUsageAsync(usage, runId, ownsOperation: true) : null;
                if (_options.PredictionPublisher is { } publisher)
                    await publisher.PublishAsync(runId, PublishAsync, cancellationToken, recordUsage).ConfigureAwait(false);
                else
                {
                    if (recordUsage is not null) await recordUsage().ConfigureAwait(false);
                    await PublishAsync().ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (pending.Source.IsCancellationRequested) { }
            catch (Exception error)
            {
                // Provider messages can contain the prompt, tokens or local paths. Never log them.
                if (LogManager.IsInitialized)
                {
                    var reason = error is NotSupportedException ? "unsupported_provider_or_model" : "request_failed";
                    Logger.Warn($"Prompt prediction skipped session={SessionId} reason={reason}");
                }
            }
            finally
            {
                await _stateGate.WaitAsync().ConfigureAwait(false);
                try { if (_prediction == pending) _prediction = null; }
                finally { _stateGate.Release(); }
                try { await pending.Cancellation.ConfigureAwait(false); }
                catch (Exception) { /* A provider's cancellation callback failed. */ }
            }
        }
    }

    // The operation has no run of its own. A newer run may be computing compaction offsets from its
    // history. Hand it the append to perform at release, without blocking the actor on the run.
    internal Task RecordPredictionUsageAsync(AgentSessionUpdateEvent usage, AgentRunId sourceRun)
        => RecordPredictionUsageAsync(usage, sourceRun, ownsOperation: false);

    // Disposal joins the admitted operation before it releases the journal and the state gate.
    private async Task RecordPredictionUsageAsync(AgentSessionUpdateEvent usage, AgentRunId sourceRun, bool ownsOperation)
    {
        await _stateGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if ((_disposed && !ownsOperation) || usage.SessionId != SessionId || usage.ProviderId != ProviderId) return;
            if (_activeRun is { } run && run.Id != sourceRun)
                (run.DeferredPredictionUsage ??= []).Add(usage);
            else
                await AppendPredictionUsageAsync([usage]).ConfigureAwait(false);
        }
        finally { _stateGate.Release(); }
    }

    private async Task AppendPredictionUsageAsync(IReadOnlyList<AgentEvent> usage)
    {
        try
        {
            var events = MaskSessionEvents(usage);
            await _store.AppendEventsAsync(_protocolFamily, _providerKey, SessionId, events, CancellationToken.None).ConfigureAwait(false);
            AddToHistory(events);
        }
        catch (Exception)
        {
            // A failed accounting write must not fail the run releasing the journal or be retried after a partial append.
            if (LogManager.IsInitialized) Logger.Warn($"Prompt prediction skipped session={SessionId} reason=usage_write_failed");
        }
    }
}
