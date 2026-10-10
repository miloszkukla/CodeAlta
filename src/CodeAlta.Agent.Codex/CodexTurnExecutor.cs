using System.Collections.Concurrent;
using CodeAlta.Agent.Runtime;

namespace CodeAlta.Agent.Codex;

internal sealed class CodexTurnExecutor(CodexModelProviderRuntimeOptions options) : IModelProviderTurnExecutor,
    IAgentProviderToolHost, IAgentProviderSessionCleanup, IAgentProviderReplayPolicy, IAgentProviderNativeContext, IAgentProviderRunLifetime, IAgentProviderToolCommit, IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, CodexSession> _sessions = new(StringComparer.Ordinal);
    private int _disposed;
    public bool PreservePendingToolCalls => true;

    public Task<AgentTurnResponse> ExecuteTurnAsync(AgentTurnRequest request,
        Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate, CancellationToken cancellationToken = default)
        => ExecuteTurnAsync(request, onUpdate, static (_, _) => ValueTask.CompletedTask, cancellationToken);

    public Task<AgentTurnResponse> ExecuteTurnAsync(AgentTurnRequest request,
        Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate,
        Func<AgentTurnSessionUpdate, CancellationToken, ValueTask> onSessionUpdate, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(onUpdate);
        ArgumentNullException.ThrowIfNull(onSessionUpdate);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (request.IsStandalone) throw new NotSupportedException("Codex owns compaction of its context.");
        return GetSession(request.SessionId).ExecuteAsync(request, onUpdate, onSessionUpdate, cancellationToken);
    }
    public void AttachRun(AgentProviderRunContext context) => GetSession(context.SessionId).AttachRun(context);
    public AgentToolDefinition? ResolveTool(string sessionId, AgentMessagePart.ToolCall toolCall, AgentToolDefinition? registered)
        => GetSession(sessionId).ResolveTool(toolCall);
    public Task? WhenToolStarts(string sessionId, AgentMessagePart.ToolCall toolCall) => Task.CompletedTask;
    public ValueTask EndRunAsync(string sessionId, AgentRunId runId)
        => _sessions.TryGetValue(sessionId, out var session) ? session.EndRunAsync(runId) : ValueTask.CompletedTask;
    public ValueTask BeforeToolAsync(string sessionId, AgentMessagePart.ToolCall call, CancellationToken cancellationToken)
        => GetSession(sessionId).BeforeToolAsync(call, cancellationToken);
    public ValueTask AfterToolAsync(string sessionId, AgentMessagePart.ToolCall call, AgentToolResult result, CancellationToken cancellationToken)
        => GetSession(sessionId).AfterToolAsync(call, result, cancellationToken);
    private CodexSession GetSession(string sessionId)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _sessions.GetOrAdd(sessionId, id => new(options, id));
    }
    public async ValueTask DisposeProviderSessionAsync(string sessionId)
    {
        if (_sessions.TryRemove(sessionId, out var session)) await session.DisposeAsync().ConfigureAwait(false);
    }
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        foreach (var id in _sessions.Keys) await DisposeProviderSessionAsync(id).ConfigureAwait(false);
    }
}
