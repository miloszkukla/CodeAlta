using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.CodexAppServer;
using XenoAtom.Logging;

namespace CodeAlta.Plugin.CodexCli;

internal sealed partial class CodexCliSession
{
    // Called with the turn gate held. Discovery and inference must both refer to the same loaded source.
    private (Connection Connection, string TurnId)? SamplingSource(AgentSessionState state)
    {
        if (CodexCliProviderState.Read(state) is not { } source || state.ProviderSessionId != source.ThreadId
            || source.Turns.LastOrDefault() is not { } turn || turn.Users != source.Users || turn.Assistants != source.Assistants
            || _connection is not { ThreadSamplingEnabled: true, InSandbox: false, TurnActive: false, Client.IsClosed: false } loaded
            || loaded.ThreadId != source.ThreadId || loaded.LastCompletedTurnId != turn.Id
            || _turns.LastOrDefault() != turn || _syncedUsers != turn.Users || _syncedAssistants != turn.Assistants
            || _unsent.Count != 0 || _pendingPreamble is not null)
            return null;
        return (loaded, turn.Id);
    }

    internal bool CanSampleThread(AgentSessionState state, bool allowWebSearch)
    {
        if (Volatile.Read(ref _disposed) != 0 || !_turnGate.Wait(0)) return false;
        try
        {
            return SamplingSource(state) is { } source && (allowWebSearch || !source.Connection.WebSearchEnabled);
        }
        finally { _turnGate.Release(); }
    }

    // Codex can select the session model without ever listing models. Validate an explicit prediction
    // override on the existing app-server rather than launching a separate provider probe.
    internal async Task<IReadOnlyList<AgentModelInfo>> GetSamplingModelsAsync(AgentSessionState state, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        if (!await _turnGate.WaitAsync(0, stop.Token).ConfigureAwait(false))
            throw new NotSupportedException("No idle Codex turn is available to sample.");

        CodexAppServerClient client;
        try
        {
            client = SamplingSource(state)?.Connection.Client
                ?? throw new NotSupportedException("The Codex thread is unavailable or has changed.");
            if (_options.Profile.Models is { Count: > 0 } known) return known;
        }
        finally { _turnGate.Release(); }

        stop.CancelAfter(_options.RequestTimeout);
        var models = await CodexCliInspector.ListAllModelsAsync(client, stop.Token).ConfigureAwait(false);
        var presented = CodexCliModels.Present(models, _options.ModelCatalog,
            CodexCliModels.ReadContextWindows(_options.Home, _options.Profile.Version));
        if (presented.Count > 0) _options.Profile.Models = presented;
        return presented;
    }

    // thread/sample requires a loaded source. Never resume, fork manually or start a replacement process here.
    // The app-server owns the ephemeral fork, intercepts the model's first response before tool dispatch,
    // and checks both the expected turn at admission and the source history revision at completion.
    internal async Task<AgentTurnResponse> SampleThreadAsync(AgentSessionState state, string instructions, string? modelId,
        AgentReasoningEffort? effort, bool allowWebSearch, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        if (!await _turnGate.WaitAsync(0, stop.Token).ConfigureAwait(false))
            throw new NotSupportedException("No idle Codex turn is available to sample.");

        Connection connection;
        string turnId;
        Task<CodexThreadSample> sampling;
        string? sampleModel;
        try
        {
            (connection, turnId) = SamplingSource(state)
                ?? throw new NotSupportedException("The Codex thread is unavailable or has changed.");
            // thread/sample has no search override. disableMcp cannot prevent a hosted web search
            // from being executed upstream, before the server sees any tool result.
            if (connection.WebSearchEnabled && !allowWebSearch)
            {
                _logger?.Info("Skipped Codex thread prediction because the thread has hosted web search enabled.");
                throw new NotSupportedException("Sampling this Codex thread requires permission to inherit hosted web search.");
            }

            sampleModel = modelId ?? connection.CurrentModel;
            stop.CancelAfter(_options.RequestTimeout);
            sampling = connection.Client.ThreadSampleAsync(connection.ThreadId, turnId, instructions, modelId,
                effort == AgentReasoningEffort.Persistent ? null : CodexCliModels.FromEffort(effort), stop.Token);
            ArmIdleTimer();
        }
        finally
        {
            // A new foreground turn can proceed while the server is canceling or completing the sample.
            _turnGate.Release();
        }

        CodexThreadSample sample;
        try { sample = await sampling.ConfigureAwait(false); }
        catch (CodexJsonRpcException error) when (error.Code == CodexErrorCodes.MethodNotFound)
        {
            throw new NotSupportedException("This Codex app-server does not support thread sampling.");
        }

        var current = false;
        if (!stop.IsCancellationRequested && sample.SourceTurnId == turnId && !string.IsNullOrWhiteSpace(sample.ResponseId)
            && await _turnGate.WaitAsync(0).ConfigureAwait(false))
        {
            try
            {
                current = ReferenceEquals(connection, _connection) && !connection.Client.IsClosed
                    && !connection.TurnActive && connection.LastCompletedTurnId == turnId;
            }
            finally { _turnGate.Release(); }
        }

        // A sample reports only its own operation, never a new context window or continuation.
        return new AgentTurnResponse
        {
            AssistantMessage = new AgentConversationMessage(AgentConversationRole.Assistant,
                current && !string.IsNullOrWhiteSpace(sample.Text) ? [new AgentMessagePart.Text(sample.Text)] : []),
            Usage = sample.InputTokens is null && sample.OutputTokens is null && sample.CachedInputTokens is null
                ? null
                : new AgentSessionUsage(
                    LastOperation: new AgentOperationUsageSnapshot(sampleModel, sample.InputTokens, sample.OutputTokens,
                        CacheReadTokens: sample.CachedInputTokens, CachedInputTokens: sample.CachedInputTokens),
                    Scope: AgentUsageScope.LastOperation, Source: AgentUsageSource.ProviderUsage, UpdatedAt: DateTimeOffset.UtcNow),
        };
    }
}
