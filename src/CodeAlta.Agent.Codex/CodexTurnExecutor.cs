using System.Text.Json;
using System.Collections.Concurrent;
using CodeAlta.Agent.Runtime;

namespace CodeAlta.Agent.Codex;

internal sealed class CodexTurnExecutor(CodexModelProviderRuntimeOptions options) : IModelProviderTurnExecutor,
    IAgentProviderToolHost, IAgentProviderSessionCleanup, IAgentProviderReplayPolicy, IAgentProviderNativeContext, IAgentProviderRunLifetime, IAgentProviderToolCommit,
    IAgentProviderToolOutcomeOrigin, IAgentProviderNativeSessions, IAgentProviderAttachments, IAgentProviderRetainedWork, IAgentProviderNativeSteering, IAgentProviderRecovery, IAgentProviderCompaction, IAgentProviderInitiatedTurns, IAgentProviderBackgroundTasks, IAsyncDisposable
{
    private readonly Lock _ownerGate = new();
    private readonly ConcurrentDictionary<string, CodexAttachment> _attachments = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CodexSession> _owners = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string Session, string Run), CodexSession> _runs = new();
    private int _disposed;
    public bool PreservePendingToolCalls => true;
    public bool HasRetainedWork => _owners.Values.Any(owner => owner.Leases.HasRetainedWork);
    internal IAgentSessionJournalStore GetJournalStore(string sessionId)
        => _attachments.TryGetValue(sessionId, out var attachment) && attachment.Context is { } context ? context.Store
            : throw new InvalidOperationException("The CodeAlta session has no attached Codex journal.");
    public Task WaitForRetirementAsync() => Task.WhenAll(_owners.Values.Select(owner => owner.Retirement));
    Task IAgentProviderRetainedWork.ShutdownAsync() => ShutdownAsync();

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
        if (request.ProcessHost is not null || request.ToolInterceptor?.IsReadOnly == true)
            throw new NotSupportedException("Native Codex requires a writable session without a CodeAlta sandbox. Use managed Codex CLI for this session.");
        if (request.IsStandalone) throw new NotSupportedException("Codex owns compaction of its context.");
        return GetRun(request.SessionId, request.RunId).ExecuteAsync(request, onUpdate, onSessionUpdate, cancellationToken);
    }
    public void AttachRun(AgentProviderRunContext context)
    {
        var owner = context.Attachment is CodexAttachment attachment ? attachment.Owner : GetSession(context.SessionId);
        if (!_runs.TryAdd((context.SessionId, context.RunId.Value), owner))
            throw new InvalidOperationException("The run already has a Codex owner.");
        try { owner.AttachRun(context); }
        catch { _runs.TryRemove((context.SessionId, context.RunId.Value), out _); throw; }
    }
    public AgentToolDefinition? ResolveTool(string sessionId, AgentMessagePart.ToolCall toolCall, AgentToolDefinition? registered)
        => GetCallOwner(sessionId, toolCall.CallId).ResolveTool(toolCall);
    public AgentToolResultOrigin FailureOrigin(string sessionId, string callId, Exception failure) => GetCallOwner(sessionId, callId).FailureOrigin(callId, failure);
    public Task? WhenToolStarts(string sessionId, AgentMessagePart.ToolCall toolCall) => Task.CompletedTask;
    public async ValueTask EndRunAsync(string sessionId, AgentRunId runId)
    {
        if (!_runs.TryGetValue((sessionId, runId.Value), out var owner)) return;
        await owner.EndRunAsync(runId).ConfigureAwait(false);
        _runs.TryRemove((sessionId, runId.Value), out _);
        await RetireIfUnusedAsync(owner).ConfigureAwait(false);
    }
    public ValueTask BeforeToolAsync(string sessionId, AgentMessagePart.ToolCall call, CancellationToken cancellationToken)
        => GetCallOwner(sessionId, call.CallId).BeforeToolAsync(call, cancellationToken);
    public ValueTask AfterToolAsync(string sessionId, AgentMessagePart.ToolCall call, AgentToolResult result, CancellationToken cancellationToken)
        => GetCallOwner(sessionId, call.CallId).AfterToolAsync(call, result, cancellationToken);

    private CodexSession GetRun(string sessionId, AgentRunId runId)
        => _runs.TryGetValue((sessionId, runId.Value), out var owner) ? owner : GetSession(sessionId);
    private CodexSession GetCallOwner(string sessionId, string callId)
        => _owners.Values.SingleOrDefault(owner => owner.SessionId == sessionId && owner.OwnsCall(callId))
            ?? throw new InvalidOperationException("The native call has no Codex owner.");
    private CodexSession GetSession(string sessionId)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        lock (_ownerGate)
        {
            if (_attachments.TryGetValue(sessionId, out var existing)) return existing.Owner;
            var owner = new CodexSession(options, sessionId) { Retire = RetireIfUnusedAsync };
            var attachment = new CodexAttachment(owner, owner.Leases.Acquire(CodexOwnerLeases.Kind.Attachment), null);
            _owners.TryAdd(owner.OwnerId, owner);
            _attachments[sessionId] = attachment;
            owner.SetAttachment(attachment);
            return owner;
        }
    }
    private static void CheckSession(AgentProviderSessionContext context)
    {
        if (context.Options.BuiltInToolRouter?.ProcessHost is not null || context.Options.ToolInterceptor?.IsReadOnly == true || context.Options.ProviderBoundary?.IsConfidential == true)
            throw new NotSupportedException("Native Codex cannot run in a sandboxed, confidential or read-only CodeAlta session.");
    }

    public object AttachSession(AgentProviderSessionContext context)
    {
        CheckSession(context);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        lock (_ownerGate)
        {
            if (_attachments.TryGetValue(context.Summary.SessionId, out var existing))
            {
                if (existing.Context is not null) throw new InvalidOperationException("The CodeAlta session already has a Codex attachment.");
                existing.Lease.Dispose();
                _attachments.TryRemove(context.Summary.SessionId, out _);
            }
            var binding = CodexSession.ReadBinding(context.State.ProviderState);
            var id = binding?.OwnerId ?? Guid.CreateVersion7().ToString();
            var owner = _owners.GetOrAdd(id, _ => new(options, context.Summary.SessionId, id) { Retire = RetireIfUnusedAsync });
            var attachment = new CodexAttachment(owner, owner.Leases.Acquire(CodexOwnerLeases.Kind.Attachment), context);
            try { owner.SetAttachment(attachment); }
            catch { attachment.Lease.Dispose(); throw; }
            _attachments[context.Summary.SessionId] = attachment;
            return attachment;
        }
    }
    public async ValueTask DetachSessionAsync(object attachment)
    {
        if (attachment is not CodexAttachment owned) throw new ArgumentException("The attachment is not owned by Codex.", nameof(attachment));
        await owned.Owner.ReleaseAttachmentAsync(owned).ConfigureAwait(false);
        lock (_ownerGate)
        {
            if (_attachments.TryGetValue(owned.Owner.SessionId, out var current) && ReferenceEquals(current, owned))
                _attachments.TryRemove(owned.Owner.SessionId, out _);
        }
        await RetireIfUnusedAsync(owned.Owner).ConfigureAwait(false);
    }
    public async ValueTask DisposeProviderSessionAsync(string sessionId)
    {
        if (_attachments.TryGetValue(sessionId, out var attachment) && attachment.Context is null) await DetachSessionAsync(attachment).ConfigureAwait(false);
    }
    private async ValueTask RetireIfUnusedAsync(CodexSession owner)
    {
        lock (_ownerGate) { if (!owner.Leases.TryRetire()) return; }
        await owner.DisposeAsync().ConfigureAwait(false);
        _owners.TryRemove(owner.OwnerId, out _);
    }
    public Task<AgentProviderAcceptedInput> SteerAsync(string sessionId, AgentRunId runId, AgentSteerOptions steer, CancellationToken cancellationToken)
        => GetRun(sessionId, runId).SteerAsync(runId, steer, cancellationToken);
    public ValueTask CommitAcceptedInputAsync(string sessionId, AgentRunId runId, string clientMessageId, IReadOnlyList<AgentConversationMessage> conversation, CancellationToken cancellationToken)
        => GetRun(sessionId, runId).CommitAcceptedInputAsync(clientMessageId, conversation, cancellationToken);
    public ValueTask<AgentTurnResponse> RebaseResponseAsync(string sessionId, AgentRunId runId, AgentTurnResponse response, IReadOnlyList<AgentConversationMessage> conversation, CancellationToken cancellationToken)
        => GetRun(sessionId, runId).RebaseResponseAsync(response, conversation, cancellationToken);
    public ValueTask CommitConversationAsync(string sessionId, AgentRunId runId, IReadOnlyList<AgentConversationMessage> conversation, CancellationToken cancellationToken)
        => GetRun(sessionId, runId).CommitConversationAsync(conversation, cancellationToken);
    public Task<AgentCompactionOutcome> CompactAsync(AgentTurnRequest request, CancellationToken cancellationToken)
    {
        if (request.ProcessHost is not null || request.ToolInterceptor?.IsReadOnly == true)
            throw new NotSupportedException("Native Codex cannot compact a sandboxed or read-only CodeAlta session.");
        return GetSession(request.SessionId).CompactAsync(request, cancellationToken);
    }
    public IDisposable OnProviderTurn(string sessionId, Action handler) => GetSession(sessionId).OnProviderTurn(handler);
    public string? GetPendingProviderTurn(string sessionId) => GetSession(sessionId).PendingProviderTurn;
    public IDisposable OnBackgroundTasksChanged(string sessionId, Action<IReadOnlyList<AgentBackgroundTask>, IReadOnlyList<AgentBackgroundTaskEnd>> handler)
        => GetSession(sessionId).OnBackgroundTasksChanged(handler);
    public IReadOnlyList<AgentBackgroundTask> GetBackgroundTasks(string sessionId) => GetSession(sessionId).BackgroundTasks;
    public Task<bool> StopBackgroundTaskAsync(string sessionId, string taskId, CancellationToken cancellationToken)
        => GetSession(sessionId).StopBackgroundTaskAsync(taskId, cancellationToken);
    public async Task<AgentProviderRecoveryResult> RecoverAsync(AgentProviderSessionContext context, CancellationToken cancellationToken)
    {
        CheckSession(context);
        var binding = CodexSession.ReadBinding(context.State.ProviderState);
        if (binding is null) return new(context.State, context.History);
        CodexSession owner;
        lock (_ownerGate)
        {
            if (_attachments.TryGetValue(context.Summary.SessionId, out var current) && current.Context is not null)
                throw new InvalidOperationException("The Codex session already has an active attachment.");
            owner = _owners.GetOrAdd(binding.OwnerId, id => new(options, context.Summary.SessionId, id) { Retire = RetireIfUnusedAsync });
        }
        var recovered = await owner.RecoverAsync(context, binding, cancellationToken).ConfigureAwait(false);
        if (recovered.State.ProviderState is null) await RetireIfUnusedAsync(owner).ConfigureAwait(false);
        return recovered;
    }
    public bool OwnsOwner(string ownerId) => _owners.ContainsKey(ownerId);
    public bool OwnsStateOwner(AgentSessionState state) => CodexSession.ReadBinding(state.ProviderState) is { } binding && OwnsOwner(binding.OwnerId);
    public async Task<IAgentSession> ResumeNativeAsync(AgentProviderSessionContext context, AgentNativeSessionBinding binding, CancellationToken token)
    {
        CheckSession(context);
        var rootHistory = await context.Store.ReadEventsAsync(binding.RootSessionId, token).ConfigureAwait(false);
        CodexOwnerCheckpoint? checkpoint = null;
        foreach (var raw in rootHistory.OfType<AgentRawEvent>().Where(raw => raw.BackendEventType == "codex.ownerCheckpoint"))
        {
            var candidate = raw.Raw.Deserialize(CodexRuntimeJsonContext.Default.CodexOwnerCheckpoint);
            if (candidate?.OwnerId != binding.RootOwnerId) continue;
            if (!candidate.MatchesOwner(binding.RootSessionId, binding.ProviderKey, options))
                return new JournalNativeSessionView(context.ProviderId, binding, context.Store);
            if (checkpoint is null || checkpoint.Sequence < candidate.Sequence) checkpoint = candidate;
        }
        if (checkpoint is null || checkpoint.Binding.ThreadId != binding.RootThreadId)
            return new JournalNativeSessionView(context.ProviderId, binding, context.Store);
        CodexSession owner;
        lock (_ownerGate)
            owner = _owners.GetOrAdd(binding.RootOwnerId, id => new(options, binding.RootSessionId, id) { Retire = RetireIfUnusedAsync });
        var rootSummary = new AgentSessionSummary { SessionId = binding.RootSessionId, ProviderId = context.ProviderId, ProtocolFamily = context.Provider.ProtocolFamily,
            ProviderKey = binding.ProviderKey, WorkingDirectory = binding.RootWorkingDirectory ?? checkpoint.WorkingDirectory, WorktreeDirectory = checkpoint.WorkingDirectory,
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
        var rootState = new AgentSessionState { SessionId = binding.RootSessionId, ProtocolFamily = context.Provider.ProtocolFamily, ProviderKey = binding.ProviderKey, UpdatedAt = DateTimeOffset.UtcNow };
        await owner.RestorePassiveOwnerAsync(context with { Summary = rootSummary, State = rootState, History = rootHistory }, checkpoint, token).ConfigureAwait(false);
        try { return await owner.ResumeChildAsync(binding, token).ConfigureAwait(false); }
        catch (CodexSession.ChildHistoryMismatchException)
        {
            await RetireIfUnusedAsync(owner).ConfigureAwait(false);
            return new JournalNativeSessionView(context.ProviderId, binding, context.Store);
        }
    }
    internal async Task ShutdownAsync()
    {
        var owners = _owners.Values.ToArray();
        foreach (var owner in owners) owner.Leases.Shutdown();
        var failures = new List<Exception>();
        foreach (var owner in owners)
        {
            try
            {
                await owner.DisposeAsync().ConfigureAwait(false);
                _owners.TryRemove(owner.OwnerId, out _);
            }
            catch (Exception ex) { failures.Add(ex); }
        }
        if (failures.Count != 0) throw new AgentDependencyRetentionException("Codex runtime", "owner shutdown", failures, this);
        _attachments.Clear();
        _runs.Clear();
    }
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { await ShutdownAsync().ConfigureAwait(false); }
        catch { Volatile.Write(ref _disposed, 0); throw; }
    }
}
