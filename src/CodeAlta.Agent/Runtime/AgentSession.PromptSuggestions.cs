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

    private async Task StartPredictionAsync(AgentPromptSuggestionStrategy.Separate strategy, AgentRunId runId, string? model)
    {
        await _stateGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed || _options.ProviderBoundary?.IsConfidential == true) return;
            // Keep only recent completed, already masked messages. Never reread a journal, replay tools, or send
            // reasoning, raw provider messages or a mutable view of the session to the background request.
            List<AgentContentCompletedEvent> messages = [];
            lock (_historyGate)
            {
                // Keep the final answer per turn. Intermediate assistant updates can otherwise displace
                // the user's question during a long tool loop.
                var haveAnswer = false;
                for (var i = _history.Count - 1; i >= Math.Max(0, _history.Count - 4096) && messages.Count < 12; i--)
                {
                    if (_history[i] is not AgentContentCompletedEvent { Kind: AgentContentKind.User or AgentContentKind.Assistant,
                        ParentActivityId: null } message || string.IsNullOrWhiteSpace(message.Content)) continue;
                    if (message.Kind == AgentContentKind.Assistant && haveAnswer) continue;
                    haveAnswer = message.Kind == AgentContentKind.Assistant;
                    messages.Add(message);
                }
            }

            if (messages.FirstOrDefault() is not { Kind: AgentContentKind.Assistant } last || last.RunId != runId) return;
            messages.Reverse();
            OperationUse operation;
            try { operation = EnterOperation(); }
            catch (ObjectDisposedException) { return; }
            var pending = _prediction = new PendingPrediction();
            _ = PredictAsync(pending, operation, strategy, runId, model, _summary.ExecutionDirectory ?? _options.WorkingDirectory ?? string.Empty, messages);
        }
        finally { _stateGate.Release(); }
    }

    private async Task PredictAsync(PendingPrediction pending, OperationUse operation, AgentPromptSuggestionStrategy.Separate strategy,
        AgentRunId runId, string? model, string workingDirectory, IReadOnlyList<AgentContentCompletedEvent> messages)
    {
        using (operation)
        using (pending.Source)
        {
            // Even a synchronous executor must run outside the foreground turn and the session gate.
            await Task.Yield();
            try
            {
                var token = pending.Source.Token;
                bool IsCurrent() => !_disposed && !token.IsCancellationRequested && SuggestionStrategy() == strategy;
                if (!IsCurrent()) return;
                var text = await strategy.PredictAsync(model, workingDirectory, messages, IsCurrent, token).ConfigureAwait(false);
                if (IsCurrent()) await PublishPromptSuggestionAsync(text, runId, token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // A failed, canceled or unsupported prediction is not a failure of the user's completed turn.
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
}
