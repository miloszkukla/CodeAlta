using System.Text.Json;
using CodeAlta.Agent.Runtime;
using CodeAlta.Codex;

namespace CodeAlta.Agent.Codex;

internal sealed partial class CodexSession
{
    private readonly SemaphoreSlim _controlGate = new(1, 1);
    private readonly Lock _noticeGate = new();
    private TaskCompletionSource<Turn>? _turnCompleted;
    private bool _compacting;
    private string? _terminalObserved;
    private string? _pendingProviderTurn;
    private TaskCompletionSource<AgentProviderRunContext>? _pendingRunReady;
    private TaskCompletionSource? _pendingTurnAcknowledged;
    private TaskCompletionSource<Turn>? _pendingTurnCompleted;
    private Action? _onProviderTurn;
    private AgentRunId? _viewInterruptRun;
    private Task? _viewInterruptTask;

    internal string? PendingProviderTurn { get { lock (_noticeGate) return _pendingProviderTurn; } }

    internal IDisposable OnProviderTurn(Action handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        bool pending;
        lock (_noticeGate) { _onProviderTurn = handler; pending = _pendingProviderTurn is not null; }
        if (pending) handler();
        return new Registration(() => { lock (_noticeGate) { if (_onProviderTurn == handler) _onProviderTurn = null; } });
    }

    private void ObserveTurnStarted(TurnStartedNotification started)
    {
        if (_compacting || _readingTurn && (_turnId is null || _terminalObserved != _turnId))
        {
            if (_turnId is not null && _turnId != started.Turn.Id) throw new IOException("Codex started overlapping native turns.");
            _turnId ??= started.Turn.Id;
            _terminalObserved = null;
            return;
        }
        Action? notify;
        lock (_noticeGate)
        {
            if (_pendingProviderTurn == started.Turn.Id) return;
            if (_pendingProviderTurn is not null && _pendingProviderTurn != started.Turn.Id)
                throw new IOException("Codex started overlapping unclaimed turns.");
            _pendingProviderTurn = started.Turn.Id;
            _pendingRunReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingTurnCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingTurnAcknowledged = new(TaskCreationOptions.RunContinuationsAsynchronously);
            notify = _onProviderTurn;
        }
        notify?.Invoke();
    }

    private async Task<AgentProviderRunContext?> RequestRunAsync(string threadId, string? turnId, CancellationToken token)
    {
        Task<AgentProviderRunContext>? pending = null;
        Task? acknowledged = null;
        lock (_noticeGate)
        {
            if (Owns(threadId) && turnId == _pendingProviderTurn)
            {
                pending = _pendingRunReady?.Task;
                acknowledged = _pendingTurnAcknowledged?.Task;
            }
        }
        if (_attachmentRetired) return null;
        if (pending is null) return _run;
        AgentProviderRunContext run;
        try { run = await pending.WaitAsync(options.ControlTimeout, token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (_attachmentRetired) { return null; }
        try { if (acknowledged is not null) await acknowledged.WaitAsync(options.ControlTimeout, token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (_attachmentRetired) { return null; }
        return run;
    }

    private void AdoptPendingTurn(string turnId, AgentRunId runId)
    {
        lock (_noticeGate)
        {
            if (_readingTurn || _pendingProviderTurn != turnId) throw new InvalidOperationException("The pending native turn changed before attachment.");
            _readingTurn = true;
            _turnId = turnId;
            _turnAcknowledged = _pendingTurnAcknowledged;
            _turnCompleted = _pendingTurnCompleted;
            _terminalObserved = _turnCompleted?.Task.IsCompletedSuccessfully == true ? turnId : null;
            lock (_replyGate) { _requestReplies.AddRange(_pendingTurnReplies); _pendingTurnReplies.Clear(); }
            _pendingProviderTurn = null;
            _pendingRunReady = null;
            _pendingTurnAcknowledged = null;
            _pendingTurnCompleted = null;
            foreach (var tool in _nativeTools.Values.Where(tool => tool.CallId.StartsWith($"codex:{_binding!.ThreadId}:{turnId}:", StringComparison.Ordinal)))
                lock (tool.Gate) tool.RunId = runId;
        }
    }

    private string? ReplyTurnId(CodexServerMessage message) => message switch
    {
        CodexServerRequest<DynamicToolCallParams, DynamicToolCallContentItems> request when Owns(request.Parameters.ThreadId) => request.Parameters.TurnId,
        CodexServerRequest<CommandExecutionRequestApprovalParams, CommandExecutionRequestApprovalResponse> request when Owns(request.Parameters.ThreadId) => request.Parameters.TurnId,
        CodexServerRequest<FileChangeRequestApprovalParams, FileChangeRequestApprovalResponse> request when Owns(request.Parameters.ThreadId) => request.Parameters.TurnId,
        CodexServerRequest<PermissionsRequestApprovalParams, PermissionsRequestApprovalResponse> request when Owns(request.Parameters.ThreadId) => request.Parameters.TurnId,
        CodexServerRequest<ToolRequestUserInputParams, ToolRequestUserInputResponse> request when Owns(request.Parameters.ThreadId) => request.Parameters.TurnId,
        CodexServerRequest<McpServerElicitationRequestParams, McpServerElicitationRequestResponse> request when Owns(request.Parameters.ThreadId) => request.Parameters.TurnId,
        CodexNotification<TurnCompletedNotification> terminal when Owns(terminal.Parameters.ThreadId) => terminal.Parameters.Turn.Id,
        _ => null,
    };

    private void TrackReply(Task reply, CodexServerMessage message)
    {
        lock (_noticeGate)
        lock (_replyGate)
        {
            _requestReplies.RemoveAll(static task => task.IsCompleted);
            _pendingTurnReplies.RemoveAll(static task => task.IsCompleted);
            if (_requestReplies.Count + _pendingTurnReplies.Count >= 64) throw new IOException("Too many outstanding Codex interactions.");
            var turnId = ReplyTurnId(message);
            (turnId is not null && turnId == _pendingProviderTurn ? _pendingTurnReplies : _requestReplies).Add(reply);
        }
    }

    private async Task<bool> ResolveOwnedTurnToolsAsync(TurnCompletedNotification terminal, CancellationToken token)
    {
        await RequestRunAsync(terminal.ThreadId, terminal.Turn.Id, token).ConfigureAwait(false);
        return await ResolveTurnToolsAsync(terminal).ConfigureAwait(false);
    }

    internal async Task<AgentProviderAcceptedInput> SteerAsync(AgentRunId runId, AgentSteerOptions steer, CancellationToken token)
    {
        using var operation = Leases.Acquire(CodexOwnerLeases.Kind.Operation);
        using var ownerLifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _ownerLifetime.Token);
        token = ownerLifetime.Token;
        await _controlGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var run = _run;
            var turnId = _turnId;
            if (run?.RunId != runId || run.ExecutionToken.IsCancellationRequested || !_readingTurn || _compacting || turnId is null ||
                steer.ExpectedTurnId is { } expected && expected != turnId)
                throw new InvalidOperationException("The expected Codex run or native turn is no longer active.");
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, run.ExecutionToken);
            if (_turnAcknowledged is { } acknowledged) await acknowledged.Task.WaitAsync(options.ControlTimeout, lifetime.Token).ConfigureAwait(false);
            if (!ReferenceEquals(run, _run) || _turnId != turnId || !_readingTurn || _compacting || run.ExecutionToken.IsCancellationRequested ||
                _terminalObserved == turnId || _turnCompleted?.Task.IsCompleted == true)
                throw new InvalidOperationException("The expected Codex run or native turn ended before steering was admitted.");
            // Steering bypasses the normal turn builder. Resolve documents and recordings for
            // Codex's text/image input here, keeping the original references in the journal.
            var message = new AgentConversationMessage(AgentConversationRole.User, AgentSession.MapInputItems(steer.Input.Items));
            var documents = AgentPdfInputs.Resolve([message], model: null);
            var resolved = AgentAudioInputs.Resolve(documents, model: null, profile: null, cache: null, asText: false);
            var input = ToInput(resolved[0]).ToList();
            if (input.Count == 0) throw new ArgumentException("Steering input must not be empty.", nameof(steer));
            var attempt = new CodexAcceptedInput { ClientMessageId = Guid.CreateVersion7().ToString(), TurnId = turnId, Input = steer.Input };
            await UpdateBindingAsync(binding => binding with { AcceptedInputs = [.. binding.AcceptedInputs, attempt] }, _request, lifetime.Token).ConfigureAwait(false);
            var receipt = await _client!.TurnSteerAsync(new() { ThreadId = _binding!.ThreadId, ExpectedTurnId = turnId, ClientUserMessageId = attempt.ClientMessageId, Input = input }, lifetime.Token).ConfigureAwait(false);
            if (receipt.TurnId != turnId) throw new IOException("Codex acknowledged steering for another native turn.");
            await UpdateBindingAsync(binding => binding with { Users = binding.Users + 1,
                AcceptedInputs = binding.AcceptedInputs.Select(item => item.ClientMessageId == attempt.ClientMessageId ? item with { Accepted = true } : item).ToArray() }, _request, CancellationToken.None).ConfigureAwait(false);
            return new(attempt.ClientMessageId, steer.Input);
        }
        finally { _controlGate.Release(); }
    }

    internal ValueTask CommitAcceptedInputAsync(string clientMessageId, IReadOnlyList<AgentConversationMessage> conversation, CancellationToken token)
        => UpdateBindingAsync(binding => binding with { HistoryHash = HistoryHash(conversation), HistoryMessages = conversation.Count,
            AcceptedInputs = binding.AcceptedInputs.Select(item => item.ClientMessageId == clientMessageId && item.Accepted ? item with { Journaled = true } : item).ToArray() }, _request, token);

    internal async Task<AgentCompactionOutcome> CompactAsync(AgentTurnRequest request, CancellationToken token)
    {
        // thread/compact/start accepts only a thread id. Do not silently run an unconditional
        // compaction or persist one-off summary instructions in the conversation.
        if (!string.IsNullOrWhiteSpace(request.CompactionInstructions))
            throw new NotSupportedException("Native Codex does not accept custom compaction instructions. Remove the instructions to compact this thread.");

        using var operation = Leases.Acquire(CodexOwnerLeases.Kind.Operation);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, _ownerLifetime.Token);
        deadline.CancelAfter(options.ControlTimeout);
        token = deadline.Token;
        await _turnGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_readingTurn || _run is not null || PendingProviderTurn is not null || Leases.HasRetainedWork)
                throw new InvalidOperationException("Codex compaction requires an idle native owner.");
            _request = request;
            await BindAsync(request, token).ConfigureAwait(false);
            _compacting = true;
            _turnId = null;
            _turnCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await UpdateBindingAsync(binding => binding with { CompactionPending = true }, request, token).ConfigureAwait(false);
            await _client!.ThreadCompactStartAsync(new() { ThreadId = _binding!.ThreadId }, token).ConfigureAwait(false);
            var compacted = false;
            await foreach (var message in _messages!.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                if (message is CodexNotification<TurnStartedNotification> started && Owns(started.Parameters.ThreadId))
                {
                    _turnId = started.Parameters.Turn.Id;
                    await UpdateBindingAsync(binding => binding with { TurnId = _turnId }, request, token).ConfigureAwait(false);
                }
                if (message is CodexNotification<ItemCompletedNotification> item && Owns(item.Parameters.ThreadId) && item.Parameters.TurnId == _turnId && item.Parameters.Item is ThreadItem.ContextCompactionThreadItem)
                    compacted = true;
                if (message is CodexNotification<ThreadTokenUsageUpdatedNotification> usage && Owns(usage.Parameters.ThreadId)) UpdateUsage(request, usage.Parameters);
                if (message is not CodexNotification<TurnCompletedNotification> ended || !Owns(ended.Parameters.ThreadId) || ended.Parameters.Turn.Id != _turnId) continue;
                if (!compacted || ended.Parameters.Turn.Status != TurnStatus.Completed)
                    throw new IOException("Codex did not report a successful native compaction outcome.");
                await UpdateBindingAsync(binding => binding with { CompactionPending = false, TurnId = null }, request, token).ConfigureAwait(false);
                return new(true, "Codex compacted its native context.", PostCompactionTokens: _usage?.Window?.CurrentTokens);
            }
            throw new IOException("Codex disconnected before compaction completed.");
        }
        catch { await AbortAsync().ConfigureAwait(false); throw; }
        finally { _compacting = false; _turnId = null; _request = null; _turnGate.Release(); }
    }

    internal async Task<AgentTargetedAbortOutcome> InterruptNativeViewAsync(AgentRunId expected, string turn, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expected.Value);
        using var operation = Leases.Acquire(CodexOwnerLeases.Kind.Operation);
        await _controlGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // The child journal publishes Started before ExecuteAsync adopts the server's pending
            // turn. Check both states under the same lock as adoption and terminal notification.
            lock (_noticeGate)
            {
                var active = _readingTurn
                    ? _turnId == turn && _terminalObserved != turn
                    : _pendingProviderTurn == turn && _pendingTurnCompleted?.Task.IsCompleted == false;
                if (_run?.RunId != expected || !active) return AgentTargetedAbortOutcome.TargetNotActive;
            }
            if (_client is null || _binding is null) throw new InvalidOperationException("The original native owner is unavailable.");
            // Once admitted, never retarget to a later turn or cancel the shared owner.
            using var deadline = new CancellationTokenSource(options.ControlTimeout);
            if (_viewInterruptRun != expected)
            {
                _viewInterruptRun = expected;
                _viewInterruptTask = _client.TurnInterruptAsync(new() { ThreadId = _binding.ThreadId, TurnId = turn }, deadline.Token);
            }
            await _viewInterruptTask!.ConfigureAwait(false);
            return AgentTargetedAbortOutcome.CancellationSignalled;
        }
        finally { _controlGate.Release(); }
    }

    private void UpdateUsage(AgentTurnRequest request, ThreadTokenUsageUpdatedNotification usage)
    {
        var last = usage.TokenUsage.Last;
        _usage = new(Window: new(last.InputTokens, usage.TokenUsage.ModelContextWindow, null),
            LastOperation: new(Model: request.ModelId, InputTokens: last.InputTokens, OutputTokens: last.OutputTokens, CachedInputTokens: last.CachedInputTokens, ReasoningTokens: last.ReasoningOutputTokens),
            Source: AgentUsageSource.CodexSessionTokenUsageUpdated, UpdatedAt: DateTimeOffset.UtcNow);
    }

    private sealed class Registration(Action release) : IDisposable
    {
        private int _released;
        public void Dispose() { if (Interlocked.Exchange(ref _released, 1) == 0) release(); }
    }
}
