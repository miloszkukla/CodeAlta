using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.CodexAppServer;

namespace CodeAlta.Plugin.CodexCli;

internal sealed partial class CodexCliSession
{
    // thread/sample requires a loaded source. Never resume, fork manually or start a replacement process here.
    // The app-server owns the ephemeral fork, intercepts the model's first response before tool dispatch,
    // and checks both the expected turn at admission and the source history revision at completion.
    internal async Task<AgentTurnResponse> SampleThreadAsync(AgentSessionState state, string instructions, string? modelId,
        AgentReasoningEffort? effort, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        if (CodexCliProviderState.Read(state) is not { } source || state.ProviderSessionId != source.ThreadId
            || source.Turns.LastOrDefault() is not { } turn || turn.Users != source.Users || turn.Assistants != source.Assistants
            || !await _turnGate.WaitAsync(0, stop.Token).ConfigureAwait(false))
            throw new NotSupportedException("No idle Codex turn is available to sample.");

        Connection connection;
        Task<CodexThreadSample> sampling;
        string? sampleModel;
        try
        {
            if (_connection is not { ThreadSamplingEnabled: true, InSandbox: false, TurnActive: false, Client.IsClosed: false } loaded
                || loaded.ThreadId != source.ThreadId || loaded.LastCompletedTurnId != turn.Id
                || _turns.LastOrDefault() != turn || _syncedUsers != turn.Users || _syncedAssistants != turn.Assistants
                || _unsent.Count != 0 || _pendingPreamble is not null)
                throw new NotSupportedException("The Codex thread is unavailable or has changed.");

            connection = loaded;
            sampleModel = modelId ?? loaded.CurrentModel;
            stop.CancelAfter(_options.RequestTimeout);
            sampling = loaded.Client.ThreadSampleAsync(source.ThreadId, turn.Id, instructions, modelId,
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
        if (!stop.IsCancellationRequested && sample.SourceTurnId == turn.Id && !string.IsNullOrWhiteSpace(sample.ResponseId)
            && await _turnGate.WaitAsync(0).ConfigureAwait(false))
        {
            try
            {
                current = ReferenceEquals(connection, _connection) && !connection.Client.IsClosed
                    && !connection.TurnActive && connection.LastCompletedTurnId == turn.Id;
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
