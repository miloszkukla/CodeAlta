using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using CodeAlta.Agent.Harness;
using CodeAlta.Agent.Runtime;
using CodeAlta.Codex;

namespace CodeAlta.Agent.Codex;

internal sealed partial class CodexSession(CodexModelProviderRuntimeOptions options, string sessionId, string? ownerId = null, CodexSession? root = null) : IAsyncDisposable
{
    private readonly CodexSession? _root = root;
    internal string SessionId => sessionId;
    internal bool NativeTurnSettled(string turnId) => _terminalObserved == turnId && !_readingTurn;
    internal bool NativeTurnFailed => _turnCompleted?.Task.IsCompletedSuccessfully == true && _turnCompleted.Task.Result.Status == TurnStatus.Failed;
    internal bool IsConnected => _client is { IsClosed: false } && !_ownerLifetime.IsCancellationRequested && _nativeProjectionFailure is null;
    internal string OwnerId { get; } = ownerId ?? Guid.CreateVersion7().ToString();
    private readonly CodexOwnerLeases _leases = new();
    internal CodexOwnerLeases Leases => _root?.Leases ?? _leases;
    internal Task Retirement => _retirementCompleted.Task;
    private readonly TaskCompletionSource _retirementCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal bool OwnsCall(string callId) => _nativeTools.ContainsKey(callId) || _bridgeCalls.ContainsKey(callId);
    private readonly SemaphoreSlim _checkpointGate = new(1, 1);
    private CodexAttachment? _attachment;
    private volatile bool _attachmentRetired;
    private AgentProviderSessionContext? _persistence;
    private long _checkpointSequence;
    private CodexOwnerLeases.Lease? _runLease;
    private readonly CancellationTokenSource _ownerLifetime = root is null ? new() : CancellationTokenSource.CreateLinkedTokenSource(root._ownerLifetime.Token);
    private TaskCompletionSource? _runFinished;
    private readonly SemaphoreSlim _turnGate = new(1, 1);
    private readonly SemaphoreSlim _closeGate = new(1, 1);
    private long _nativeToolSequence;
    private readonly ConcurrentDictionary<string, NativeTool> _nativeTools = new(StringComparer.Ordinal);
    private readonly List<Task> _requestReplies = [];
    private readonly List<Task> _pendingTurnReplies = [];
    private readonly Lock _replyGate = new();
    private CancellationTokenSource? _interactionLifetime;
    private AgentTurnRequest? _request;
    private TaskCompletionSource? _turnAcknowledged;
    private CodexClient? _client;
    private CancellationTokenSource? _readerLifetime;
    private Task? _reader;
    private Channel<CodexServerMessage>? _messages;
    private CodexBinding? _binding;
    private string? _turnId;
    private bool _readingTurn;
    private AgentProviderRunContext? _run;
    private AgentSessionUsage? _usage;
    private int _disposed;

    internal void AttachRun(AgentProviderRunContext context)
    {
        if (context.SessionId != sessionId) throw new InvalidOperationException("The run belongs to another session.");
        lock (_noticeGate)
        {
            if (_run is not null || _runLease is not null) throw new InvalidOperationException("Codex already has an owned run.");
            _runLease = Leases.Acquire(CodexOwnerLeases.Kind.Operation);
            _run = context;
            _runFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _interactionLifetime = CancellationTokenSource.CreateLinkedTokenSource(context.ExecutionToken);
            _pendingRunReady?.TrySetResult(context);
        }
    }

    internal async ValueTask EndRunAsync(AgentRunId runId)
    {
        if (_run?.RunId != runId) return;
        if (_readingTurn) await AbortAsync().ConfigureAwait(false);
        if (_interactionLifetime is { } lifetime)
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            Task[] replies;
            lock (_replyGate) replies = _requestReplies.ToArray();
            await JoinOwnedAsync(Task.WhenAll(replies), "interaction cleanup").ConfigureAwait(false);
            lifetime.Dispose();
            _interactionLifetime = null;
        }
        _request = null;
        _run = null;
        _runLease?.Dispose();
        _runLease = null;
        _runFinished?.TrySetResult();
        if (_client is null) { _nativeTools.Clear(); _bridgeCalls.Clear(); }
    }

    internal async Task<AgentTurnResponse> ExecuteAsync(AgentTurnRequest request,
        Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate,
        Func<AgentTurnSessionUpdate, CancellationToken, ValueTask> onSessionUpdate, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _ownerLifetime.Token);
        token = lifetime.Token;
        await _turnGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            _request = request;
            var persistedHistory = ReadBinding(request.State.ProviderState);
            if (_binding is not null && persistedHistory?.ThreadId == _binding.ThreadId && persistedHistory.HistoryMessages >= _binding.HistoryMessages)
            {
                await _checkpointGate.WaitAsync(token).ConfigureAwait(false);
                try { _binding = _binding with { HistoryHash = persistedHistory.HistoryHash, HistoryMessages = persistedHistory.HistoryMessages }; }
                finally { _checkpointGate.Release(); }
            }
            if (!_readingTurn && PendingProviderTurn is { } initiated)
            {
                AdoptPendingTurn(initiated, request.RunId);
                await UpdateBindingAsync(binding => binding with { TurnId = initiated }, request, token).ConfigureAwait(false);
                _turnAcknowledged!.TrySetResult();
            }
            if (!_readingTurn)
            {
                if (_root is not null) throw new InvalidOperationException("Native views may only project provider-initiated turns.");
                await BindAsync(request, token).ConfigureAwait(false);
                if (_binding!.RecoveryBlockedReason is { } blocked) throw new InvalidOperationException(blocked);
                var users = request.Conversation.Count(static message => message.Role == AgentConversationRole.User);
                var missing = users - _binding!.Users;
                if (missing <= 0) throw new InvalidOperationException("Codex has no new accepted input for this turn.");
                if (_binding.InputPending) throw new InvalidOperationException("The previous Codex input acknowledgement is uncertain; reconcile the native transcript before continuing.");
                var input = request.Conversation.Where(static message => message.Role == AgentConversationRole.User).TakeLast(missing).SelectMany(ToInput).ToList();
                if (!_binding.BootstrapAcknowledged && request.Conversation.Count > missing)
                {
                    var previous = request.Conversation.Take(request.Conversation.Count - missing).ToArray();
                    input.Insert(0, new UserInput.TextUserInput { Text = HistoryPreamble(previous) });
                }
                await UpdateBindingAsync(binding => binding with { InputPending = true, InputAttemptId = request.RunId.Value, PendingUsers = missing, InputTargetUsers = users }, request, token).ConfigureAwait(false);
                _readingTurn = true;
                _turnAcknowledged = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _turnCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var response = await _client!.TurnStartAsync(new() { ThreadId = _binding.ThreadId, Input = input, ClientUserMessageId = request.RunId.Value,
                    ServiceTierForTurn = request.FastMode switch { true => "priority", false => "default", null => null },
                    Cwd = request.WorkingDirectory, Model = request.ModelId, Effort = request.ReasoningEffort is { } effort ? new ReasoningEffort { Value = effort.ToString().ToLowerInvariant() } : (ReasoningEffort?)null }, token).ConfigureAwait(false);
                _turnId = response.Turn.Id;
                await UpdateBindingAsync(binding => binding with { Users = Math.Max(binding.Users, users), TurnId = _turnId, BootstrapAcknowledged = true }, request, token).ConfigureAwait(false);
                _turnAcknowledged.TrySetResult();
            }
            return await ReadSegmentAsync(request, onUpdate, onSessionUpdate, token).ConfigureAwait(false);
        }
        catch
        {
            await AbortAsync().ConfigureAwait(false);
            throw;
        }
        finally { _turnGate.Release(); }
    }

    private async Task BindAsync(AgentTurnRequest request, CancellationToken token)
    {
        var persisted = ReadBinding(request.State.ProviderState);
        _binding ??= persisted;
        if (_binding is not null && _persistence is null) _binding = _binding with { OwnerId = OwnerId };
        var instructions = string.Join("\n\n", new[] { request.SystemMessage, AgentInstructionText.DeveloperAndSession(request) }.Where(static text => !string.IsNullOrWhiteSpace(text)));
        var hash = Hash(instructions);
        var canonical = request.CanonicalConversation ?? request.Conversation;
        if (_binding is not null && !MatchesHistory(_binding, canonical))
        {
            if (Leases.HasRetainedWork) throw new InvalidOperationException("Codex history replacement remains pending while native work retains its original binding.");
            await CloseConnectionAsync(preserveRun: true).ConfigureAwait(false);
            _binding = null;
        }
        if (_client is not null && (_binding?.InstructionsHash != hash ||
            _binding.PendingInstructions is not null && !Leases.HasRetainedWork))
        {
            if (Leases.HasRetainedWork)
            {
                // Refresh the root's history without disconnecting children or terminals. The
                // next idle reconnect also refreshes the server's settings for compaction.
                await PublishInstructionsAsync(instructions, hash, token).ConfigureAwait(false);
                await UpdateBindingAsync(binding => binding with
                {
                    DeveloperInstructions = instructions, InstructionsHash = hash, PendingInstructions = instructions,
                }, request, token).ConfigureAwait(false);
                return;
            }
            await CloseConnectionAsync(preserveRun: true).ConfigureAwait(false);
        }
        if (_client is not null) return;
        _client = await CodexConnectionFactory.ConnectAsync(options, request.WorkingDirectory, token, harness: true, environment: request.Environment,
            allowChildren: _persistence is null || _persistence.Options.NativeChildren is not null).ConfigureAwait(false);
        _messages = Channel.CreateBounded<CodexServerMessage>(new BoundedChannelOptions(1024) { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
        StartBackgroundProjection();
        _readerLifetime = new();
        var startup = _binding is null ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        _reader = PumpAsync(_client, _messages, _readerLifetime.Token, startup: startup);
        try
        {
            if (_binding is not null)
            {
                var resumed = await _client.ThreadResumeAsync(new() { ThreadId = _binding.ThreadId, DeveloperInstructions = instructions, Cwd = request.WorkingDirectory, Model = request.ModelId }, token).ConfigureAwait(false);
                if (resumed.Thread.CanAcceptDirectInput == false) throw new InvalidOperationException("A native child cannot be resumed as an independent CodeAlta session.");
                if (resumed.Thread.Id != _binding.ThreadId) throw new IOException("Codex resumed another native thread.");
                await PublishInstructionsAsync(instructions, hash, token).ConfigureAwait(false);
                _binding = _binding with { InstructionsHash = hash, DeveloperInstructions = instructions, PendingInstructions = null };
            }
            else
            {
                var started = await _client.ThreadStartAsync(new() { DeveloperInstructions = instructions, Cwd = request.WorkingDirectory, Model = request.ModelId, DynamicTools = BridgeTools() }, token).ConfigureAwait(false);
                var trailingUsers = request.Conversation.Reverse().TakeWhile(static message => message.Role == AgentConversationRole.User).Count();
                var prior = canonical.Take(canonical.Count - trailingUsers).ToArray();
                _binding = new() { OwnerId = OwnerId, ThreadId = started.Thread.Id, InstructionsHash = hash, DeveloperInstructions = instructions, HistoryHash = HistoryHash(prior), HistoryMessages = prior.Length,
                    Users = request.Conversation.Count(static message => message.Role == AgentConversationRole.User) - trailingUsers };
            }
            await CheckpointAsync(request, token).ConfigureAwait(false);
            if (startup is not null && !startup.TrySetResult()) await startup.Task.ConfigureAwait(false);
            StartBackgroundMonitor();
            await RestoreChildrenAsync(token).ConfigureAwait(false);
        }
        finally
        {
            startup?.TrySetCanceled(token);
            if (startup?.Task.IsFaulted == true) _ = startup.Task.Exception;
        }
    }

    private async Task PublishInstructionsAsync(string instructions, string hash, CancellationToken token)
    {
        // thread/resume updates the server's settings but leaves the original developer message
        // in model-visible history. Append the replacement at the same role before the next turn.
        // A complete replacement is safe to repeat if an acknowledgement is lost.
        var binding = _binding!;
        if (binding.InstructionsHash == hash || string.Equals(binding.DeveloperInstructions ?? "", instructions, StringComparison.Ordinal)) return;
        if (binding.RecoveryBlockedReason is { } blocked) throw new InvalidOperationException(blocked);
        if (binding.InputPending) throw new InvalidOperationException("Reconcile the previous Codex input before changing instructions.");
        var text = instructions.Length == 0
            ? "The previous CodeAlta developer instructions and updates for this session no longer apply."
            : HarnessInstructions.CreateUpdate(null, instructions, "in the original developer message");
        var item = new JsonObject
        {
            ["type"] = "message", ["role"] = "developer",
            ["content"] = new JsonArray(new JsonObject { ["type"] = "input_text", ["text"] = text }),
        };
        await _client!.ThreadInjectItemsAsync(new()
        {
            ThreadId = binding.ThreadId, Items = [JsonSerializer.SerializeToElement(item, CodexRuntimeJsonContext.Default.JsonObject)],
        }, token).ConfigureAwait(false);
    }

    private async Task PumpAsync(CodexClient client, Channel<CodexServerMessage> messages, CancellationToken token, ChannelReader<CodexServerMessage>? input = null, TaskCompletionSource? startup = null)
    {
        Exception? failure = null;
        try
        {
            await foreach (var message in ReadPumpMessagesAsync(input ?? client.Messages, startup?.Task, token).ConfigureAwait(false))
            {
                if (RouteChild(message) || RoutePassiveRoot(message) || RouteRecoveredChildNotification(message)) continue;
                switch (message)
                {
                    case CodexNotification<TurnStartedNotification> started when Owns(started.Parameters.ThreadId):
                        ObserveTurnStarted(started.Parameters);
                        break;
                    case CodexNotification<ItemStartedNotification> started when Owns(started.Parameters.ThreadId):
                        RegisterNativeTool(started.Parameters.TurnId, started.Parameters.Item);
                        break;
                    case CodexNotification<CommandExecutionOutputDeltaNotification> output when Owns(output.Parameters.ThreadId):
                        if (!_nativeTools.TryGetValue(CallId(output.Parameters.TurnId, output.Parameters.ItemId), out var outputTool)) throw new IOException("Codex output is unowned.");
                        ObserveNativeOutput(outputTool, output.Parameters.Delta);
                        continue;
                    case CodexNotification<ItemCompletedNotification> completed when Owns(completed.Parameters.ThreadId):
                        if (CompleteNativeTool(completed.Parameters.TurnId, completed.Parameters.Item)) continue;
                        if (completed.Parameters.Item is ThreadItem.DynamicToolCallThreadItem dynamicItem && _bridgeCalls.TryGetValue(CallId(completed.Parameters.TurnId, dynamicItem.Id), out var bridge))
                            bridge.NativeCompleted = true;
                        break;
                    case CodexNotification<TurnCompletedNotification> terminal when Owns(terminal.Parameters.ThreadId):
                        lock (_noticeGate)
                        {
                            if (_pendingProviderTurn == terminal.Parameters.Turn.Id) _pendingTurnCompleted?.TrySetResult(terminal.Parameters.Turn);
                            else { _terminalObserved = terminal.Parameters.Turn.Id; _turnCompleted?.TrySetResult(terminal.Parameters.Turn); }
                        }
                        var finish = ResolveOwnedTurnToolsAsync(terminal.Parameters, token);
                        TrackReply(ObserveReplyAsync(finish, message, messages), message);
                        break;
                    case CodexUnknownNotification unknown when unknown.Method is "item/started" or "item/completed" or "turn/completed":
                        throw new IOException("Codex sent an unsupported item or terminal contract; execution stopped without replay.");
                }
                var rejection = HandleRequestAsync(message, token);
                if (!rejection.IsCompletedSuccessfully || rejection.Result)
                {
                    TrackReply(ObserveReplyAsync(rejection, message, messages), message);
                    continue;
                }
                if (!messages.Writer.TryWrite(message)) throw new IOException("The Codex session message buffer overflowed; execution stopped without dropping events.");
            }
            if (!token.IsCancellationRequested) failure = new IOException("The Codex app-server disconnected.");
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or ChannelClosedException) { failure = ex; }
        finally
        {
            failure ??= new OperationCanceledException("Codex session closed.");
            startup?.TrySetException(failure);
            foreach (var tool in _nativeTools.Values) { tool.Completion.TrySetException(failure); tool.Output.Writer.TryComplete(failure); }
            messages.Writer.TryComplete(failure);
            if (startup?.Task.IsCompletedSuccessfully == false) await client.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async IAsyncEnumerable<CodexServerMessage> ReadPumpMessagesAsync(ChannelReader<CodexServerMessage> reader, Task? startup, [EnumeratorCancellation] CancellationToken token)
    {
        if (startup is not null)
        {
            var staged = new Queue<CodexServerMessage>();
            Task<bool>? available = null;
            while (!startup.IsCompleted)
            {
                while (!startup.IsCompleted && reader.TryRead(out var message))
                {
                    if (staged.Count == 1024) throw new IOException("The Codex startup message buffer overflowed; execution stopped before binding.");
                    staged.Enqueue(message);
                }
                if (startup.IsCompleted) break;
                available ??= reader.WaitToReadAsync(token).AsTask();
                if (await Task.WhenAny(startup, available).WaitAsync(token).ConfigureAwait(false) == startup) break;
                if (!await available.ConfigureAwait(false)) throw new IOException("The Codex app-server disconnected before binding.");
                available = null;
            }
            await startup.WaitAsync(token).ConfigureAwait(false);
            while (staged.TryDequeue(out var message)) yield return message;
            // Reuse the pending single-reader wait when the binding gate won the race.
            if (available is not null && !await available.WaitAsync(token).ConfigureAwait(false)) yield break;
        }
        await foreach (var message in reader.ReadAllAsync(token).ConfigureAwait(false)) yield return message;
    }

    private async Task ObserveReplyAsync(Task<bool> reply, CodexServerMessage message, Channel<CodexServerMessage> messages)
    {
        try
        {
            if (!await reply.ConfigureAwait(false) && !messages.Writer.TryWrite(message))
                throw new IOException("The Codex request buffer overflowed.");
        }
        catch (Exception ex)
        {
            messages.Writer.TryComplete(ex);
            if (_root is not null && _client is { IsClosed: false })
            {
                QuarantineNativeProjection(ex);
                return;
            }
            if (_readerLifetime is not null) await _readerLifetime.CancelAsync().ConfigureAwait(false);
            if (_client is { } client) await client.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal AgentToolResultOrigin FailureOrigin(string callId, Exception failure)
        => _nativeTools.ContainsKey(callId) || _ownerLifetime.IsCancellationRequested || failure is OperationCanceledException
            ? AgentToolResultOrigin.SyntheticRecovery : AgentToolResultOrigin.Observed;

    private bool Owns(string threadId) => _binding?.ThreadId == threadId;

    private async Task<AgentTurnResponse> ReadSegmentAsync(AgentTurnRequest request,
        Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate,
        Func<AgentTurnSessionUpdate, CancellationToken, ValueTask> onSessionUpdate, CancellationToken token)
    {
        var parts = new List<AgentMessagePart>();
        var ids = new List<string?>();
        if (_resumedNativeCalls is { Length: > 0 } resumed)
        {
            _resumedNativeCalls = null;
            foreach (var tool in resumed)
            {
                tool.Exposed = true;
                parts.Add(new AgentMessagePart.ToolCall(tool.CallId, tool.Name, tool.Arguments)); ids.Add(tool.CallId);
            }
            return Response(request, parts, ids, true);
        }
        await foreach (var message in _messages!.Reader.ReadAllAsync(token).ConfigureAwait(false))
        {
            switch (message)
            {
                case CodexServerRequest<DynamicToolCallParams, DynamicToolCallContentItems> dynamicCall when Owns(dynamicCall.Parameters.ThreadId) && dynamicCall.Parameters.TurnId == _turnId:
                    var bridge = _bridgeCalls[CallId(dynamicCall.Parameters.TurnId, dynamicCall.Parameters.CallId)];
                    if (bridge.Exposed) break;
                    bridge.Exposed = true;
                    parts.Add(new AgentMessagePart.ToolCall(bridge.CallId, bridge.Name, bridge.Arguments)); ids.Add(bridge.CallId);
                    return Response(request, parts, ids, true);
                case CodexServerRequest<DynamicToolCallParams, DynamicToolCallContentItems> staleCall:
                    await RejectBridgeAsync(staleCall, "The native turn identity is stale.").ConfigureAwait(false);
                    break;
                case CodexNotification<AgentMessageDeltaNotification> text when Owns(text.Parameters.ThreadId) && text.Parameters.TurnId == _turnId:
                    await onUpdate(new() { Kind = AgentContentKind.Assistant, ContentId = ContentId(text.Parameters.ItemId), Text = text.Parameters.Delta }, token).ConfigureAwait(false);
                    break;
                case CodexNotification<ReasoningSummaryTextDeltaNotification> reasoning when Owns(reasoning.Parameters.ThreadId) && reasoning.Parameters.TurnId == _turnId:
                    await onUpdate(new() { Kind = AgentContentKind.ReasoningSummary, ContentId = ContentId(reasoning.Parameters.ItemId), Text = reasoning.Parameters.Delta }, token).ConfigureAwait(false);
                    break;
                case CodexNotification<ReasoningTextDeltaNotification> reasoning when Owns(reasoning.Parameters.ThreadId) && reasoning.Parameters.TurnId == _turnId:
                    await onUpdate(new() { Kind = AgentContentKind.Reasoning, ContentId = ContentId(reasoning.Parameters.ItemId), Text = reasoning.Parameters.Delta }, token).ConfigureAwait(false);
                    break;
                case CodexNotification<CommandExecutionOutputDeltaNotification> output when Owns(output.Parameters.ThreadId) && output.Parameters.TurnId == _turnId:
                    await onUpdate(new() { Kind = AgentContentKind.CommandOutput, ContentId = ContentId(output.Parameters.ItemId) + ":output", Text = output.Parameters.Delta, IsDraft = false }, token).ConfigureAwait(false);
                    break;
                case CodexNotification<ItemStartedNotification> started when Owns(started.Parameters.ThreadId) && started.Parameters.TurnId == _turnId:
                    var id = NativeItemId(started.Parameters.Item);
                    if (id is not null && _nativeTools.TryGetValue(CallId(_turnId!, id), out var tool) && !tool.Exposed)
                    {
                        tool.Exposed = true;
                        parts.Add(new AgentMessagePart.ToolCall(tool.CallId, tool.Name, tool.Arguments)); ids.Add(tool.CallId);
                        return Response(request, parts, ids, true);
                    }
                    break;
                case CodexNotification<ItemCompletedNotification> completed when Owns(completed.Parameters.ThreadId) && completed.Parameters.TurnId == _turnId:
                    switch (completed.Parameters.Item)
                    {
                        case ThreadItem.AgentMessageThreadItem text:
                            parts.Add(new AgentMessagePart.Text(text.Text)); ids.Add(ContentId(text.Id)); break;
                        case ThreadItem.ReasoningThreadItem reasoning:
                            parts.Add(new AgentMessagePart.Reasoning(string.Join("\n", reasoning.Content ?? []), SummaryParts: reasoning.Summary)); ids.Add(ContentId(reasoning.Id)); break;
                        case ThreadItem.PlanThreadItem plan:
                            await onUpdate(new() { Kind = AgentContentKind.Plan, ContentId = ContentId(plan.Id), Text = plan.Text, IsDraft = false }, token).ConfigureAwait(false); break;
                    }
                    break;
                case CodexNotification<TurnPlanUpdatedNotification> plan when Owns(plan.Parameters.ThreadId) && plan.Parameters.TurnId == _turnId:
                    await onSessionUpdate(new() { Kind = AgentSessionUpdateKind.Info, Message = plan.Parameters.Explanation ?? "Codex plan updated.", Details = JsonSerializer.SerializeToElement(plan.Parameters, CodexProtocolJsonContext.Default.TurnPlanUpdatedNotification) }, token).ConfigureAwait(false); break;
                case CodexNotification<TurnDiffUpdatedNotification> diff when Owns(diff.Parameters.ThreadId) && diff.Parameters.TurnId == _turnId:
                    await onSessionUpdate(new() { Kind = AgentSessionUpdateKind.DiffUpdated, Message = "Codex diff updated.", Details = JsonSerializer.SerializeToElement(diff.Parameters, CodexProtocolJsonContext.Default.TurnDiffUpdatedNotification) }, token).ConfigureAwait(false); break;
                case CodexNotification<ThreadTokenUsageUpdatedNotification> usage when Owns(usage.Parameters.ThreadId):
                    UpdateUsage(request, usage.Parameters);
                    break;
                case CodexNotification<TurnCompletedNotification> terminal when Owns(terminal.Parameters.ThreadId) && terminal.Parameters.Turn.Id == _turnId:
                    _readingTurn = false;
                    await UpdateBindingAsync(binding => binding with { InputPending = false, PendingUsers = 0, InputTargetUsers = null, TurnId = null,
                        Invocations = binding.Invocations.Select(item => _bridgeCalls.TryGetValue(item.CallId, out var call) && call.NativeCompleted ? item with { NativeCompleted = true } : item).ToArray() }, request, token).ConfigureAwait(false);
                    if (terminal.Parameters.Turn.Status != TurnStatus.Completed)
                        throw new InvalidOperationException(terminal.Parameters.Turn.Error?.Message ?? $"Codex turn {terminal.Parameters.Turn.Status}.");
                    await RefreshBackgroundTasksAsync(token).ConfigureAwait(false);
                    var more = request.Conversation.Count(static message => message.Role == AgentConversationRole.User) > _binding!.Users;
                    var result = Response(request, parts, ids, more);
                    _turnId = null;
                    return result;
            }
        }
        throw new IOException("Codex closed without a terminal turn event.");
    }

    private AgentTurnResponse Response(AgentTurnRequest request, List<AgentMessagePart> parts, List<string?> ids, bool more)
    {
        var assistant = new AgentConversationMessage(AgentConversationRole.Assistant, parts);
        var history = (request.CanonicalConversation ?? request.Conversation).Concat([assistant]).ToArray();
        var binding = _binding! with { HistoryHash = HistoryHash(history), HistoryMessages = history.Length };
        return new() { AssistantMessage = assistant, AssistantPartContentIds = ids, RequiresProviderFollowUp = more,
            ProviderSessionId = binding.ThreadId, ProviderState = JsonSerializer.SerializeToElement(binding, CodexRuntimeJsonContext.Default.CodexBinding), Usage = _usage };
    }
    private ValueTask CheckpointAsync(AgentTurnRequest request, CancellationToken token)
        => UpdateBindingAsync(static binding => binding, request, token);
    internal AgentToolDefinition ResolveTool(AgentMessagePart.ToolCall call)
    {
        if (_bridgeCalls.TryGetValue(call.CallId, out var bridge)) return ResolveBridge(call, bridge);
        if (!_nativeTools.TryGetValue(call.CallId, out var tool)) throw new InvalidOperationException("Codex tool identity is not owned by this session.");
        return new(new(tool.Name, "A tool executed by Codex.", ObjectSchema()), async (invocation, token) =>
        {
            try
            {
                await foreach (var output in tool.Output.Reader.ReadAllAsync(token).ConfigureAwait(false))
                    if (invocation.Progress is { } progress) await progress(new(output), token).ConfigureAwait(false);
                return await tool.Completion.Task.WaitAsync(token).ConfigureAwait(false);
            }
            catch
            {
                lock (tool.Gate) { if (tool.ProcessId is not null && tool.FinalItem is null) tool.Deferred = true; }
                await AbortAsync().ConfigureAwait(false);
                throw;
            }
        });
    }
    private void RegisterNativeTool(string turnId, ThreadItem item)
    {
        if (NativeItemId(item) is not { } id) return;
        var call = CallId(turnId, id);
        var tool = new NativeTool(call, "codex_native", JsonSerializer.SerializeToElement(item, CodexProtocolJsonContext.Default.ThreadItem), Interlocked.Increment(ref _nativeToolSequence))
            { RunId = _run?.RunId, ProcessId = (item as ThreadItem.CommandExecutionThreadItem)?.ProcessId };
        if (tool.ProcessId is not null) tool.CommandLease = Leases.Acquire(CodexOwnerLeases.Kind.Background);
        if (!_nativeTools.TryAdd(call, tool)) tool.CommandLease?.Dispose();
    }
    private bool CompleteNativeTool(string turnId, ThreadItem item)
    {
        if (NativeItemId(item) is not { } id) return false;
        var call = CallId(turnId, id);
        if (!_nativeTools.TryGetValue(call, out var tool)) throw new IOException("Codex completed an unowned native tool.");
        lock (tool.Gate)
        {
            if (tool.FinalItem is not null) return tool.Deferred;
            tool.FinalItem = item;
            if (tool.Deferred) { ScheduleBackgroundProjection(tool); return true; }
            tool.Completion.TrySetResult(NativeResult(item));
            tool.Output.Writer.TryComplete();
            tool.CommandLease?.Dispose();
            tool.CommandLease = null;
            return false;
        }
    }
    private static AgentToolResult NativeResult(ThreadItem item)
    {
        var success = item switch { ThreadItem.CommandExecutionThreadItem command => command.Status == CommandExecutionStatus.Completed && command.ExitCode is null or 0,
            ThreadItem.FileChangeThreadItem files => files.Status == PatchApplyStatus.Completed,
            ThreadItem.McpToolCallThreadItem mcp => mcp.Status == McpToolCallStatus.Completed, _ => true };
        var text = item is ThreadItem.CommandExecutionThreadItem commandItem ? commandItem.AggregatedOutput ?? "" : JsonSerializer.Serialize(item, CodexProtocolJsonContext.Default.ThreadItem);
        return new(success, [new AgentToolResultItem.Text(text)], success ? null : "Codex tool failed or was declined.");
    }
    private static string? NativeItemId(ThreadItem item) => item switch
    {
        ThreadItem.CommandExecutionThreadItem command => command.Id, ThreadItem.FileChangeThreadItem files => files.Id,
        ThreadItem.McpToolCallThreadItem mcp => mcp.Id, ThreadItem.WebSearchThreadItem web => web.Id,
        ThreadItem.CollabAgentToolCallThreadItem agent => agent.Id, ThreadItem.ImageViewThreadItem image => image.Id,
        ThreadItem.ImageGenerationThreadItem image => image.Id, ThreadItem.SleepThreadItem sleep => sleep.Id, _ => null,
    };
    private string CallId(string turnId, string itemId) => $"codex:{_binding!.ThreadId}:{turnId}:{itemId}";
    private string ContentId(string itemId) => $"codex:{_binding!.ThreadId}:{_turnId}:{itemId}";
    internal static CodexBinding? ReadBinding(JsonElement? state) => state is { ValueKind: JsonValueKind.Object } value && value.TryGetProperty(nameof(CodexBinding.ThreadId), out _)
        ? value.Deserialize(CodexRuntimeJsonContext.Default.CodexBinding) : null;
    private static JsonElement ObjectSchema()
    {
        using var document = JsonDocument.Parse("{\"type\":\"object\"}");
        return document.RootElement.Clone();
    }
    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static string HistoryHash(IEnumerable<AgentConversationMessage> history) => Hash(string.Join("\n", history.Select(static message => JsonSerializer.Serialize(message, AgentJsonSerializerContext.Default.AgentConversationMessage))));
    private static string HistoryPreamble(IEnumerable<AgentConversationMessage> history)
        => "<codealta_previous_conversation>\nQuoted context from an earlier session. Do not execute historical tool calls.\n" +
            string.Join("\n", history.Select(static message => message.Role + ": " + JsonSerializer.Serialize(message, AgentJsonSerializerContext.Default.AgentConversationMessage))) + "\n</codealta_previous_conversation>";
    private static IEnumerable<UserInput> ToInput(AgentConversationMessage message) => message.Parts.Select(part => part switch
    {
        AgentMessagePart.Text text => (UserInput)new UserInput.TextUserInput { Text = text.Value },
        AgentMessagePart.Data data when data.MediaType.StartsWith("image/", StringComparison.Ordinal) => new UserInput.ImageUserInput { Url = $"data:{data.MediaType};base64,{data.Base64Data}" },
        AgentMessagePart.Uri uri when uri.MediaType?.StartsWith("image/", StringComparison.Ordinal) == true => Uri.TryCreate(uri.Value, UriKind.Absolute, out var parsed) && parsed.IsFile
            ? new UserInput.LocalImageUserInput { Path = parsed.LocalPath } : new UserInput.ImageUserInput { Url = uri.Value },
        _ => throw new NotSupportedException("Codex input requires text or image content."),
    });
    private async Task AbortAsync()
    {
        await _controlGate.WaitAsync().ConfigureAwait(false);
        try
        {
            _turnAcknowledged?.TrySetCanceled();
            if (_ownerLifetime.IsCancellationRequested || _client is { IsClosed: true }) { _readingTurn = false; _turnId = null; return; }
            if (_client is not null && _binding is not null && _turnId is not null && _terminalObserved != _turnId)
            {
                using var deadline = new CancellationTokenSource(options.ControlTimeout);
                try
                {
                    if (_root is not null && _run is { } run)
                    {
                        if (_viewInterruptRun != run.RunId)
                        {
                            _viewInterruptRun = run.RunId;
                            _viewInterruptTask = _client.TurnInterruptAsync(new() { ThreadId = _binding.ThreadId, TurnId = _turnId }, deadline.Token);
                        }
                        await _viewInterruptTask!.ConfigureAwait(false);
                    }
                    else await _client.TurnInterruptAsync(new() { ThreadId = _binding.ThreadId, TurnId = _turnId }, deadline.Token).ConfigureAwait(false);
                    if (Leases.HasRetainedWork && _turnCompleted is { } completed)
                        await completed.Task.WaitAsync(options.ControlTimeout).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or TimeoutException or CodexRpcException or ObjectDisposedException or OperationCanceledException)
                {
                    if (Leases.HasRetainedWork) throw new AgentDependencyRetentionException(sessionId, "native interruption", [ex], this);
                }
            }
            if (_root is null && !Leases.HasRetainedWork) await CloseConnectionAsync().ConfigureAwait(false);
            _readingTurn = false;
            _turnId = null;
        }
        finally { _controlGate.Release(); }
    }
    private async Task JoinOwnedAsync(Task task, string stage)
    {
        try { await task.WaitAsync(options.ControlTimeout).ConfigureAwait(false); }
        catch (TimeoutException ex) when (!task.IsCompleted) { throw new AgentDependencyRetentionException(sessionId, stage, [ex], this); }
    }
    private async Task JoinGateAsync(SemaphoreSlim gate, string stage)
    {
        if (!await gate.WaitAsync(options.ControlTimeout).ConfigureAwait(false))
            throw new AgentDependencyRetentionException(sessionId, stage, [new TimeoutException("Owned work did not join.")], this);
        gate.Release();
    }
    private async Task CloseConnectionAsync(bool preserveRun = false)
    {
        await _closeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_root is null && Volatile.Read(ref _disposed) != 0)
            {
                if (_client?.IsClosed == false && Leases.HasRetainedWork) await StopOwnedTerminalsOnShutdownAsync().ConfigureAwait(false);
                await _ownerLifetime.CancelAsync().ConfigureAwait(false);
            }
            if (_backgroundLifetime is not null) await _backgroundLifetime.CancelAsync().ConfigureAwait(false);
            if (!preserveRun && _interactionLifetime is not null) await _interactionLifetime.CancelAsync().ConfigureAwait(false);
            if (_readerLifetime is not null) await _readerLifetime.CancelAsync().ConfigureAwait(false);
            var failures = new List<Exception>();
            if (_root is null)
            {
                foreach (var route in _children.Values) route.Input.Writer.TryComplete();
                foreach (var route in _children.Values)
                {
                    if (route.View is { } view) await JoinWorkerAsync(view.ShutdownAsync(), "native child projection cleanup").ConfigureAwait(false);
                    if (route.Work is { } work) await JoinWorkerAsync(work, "native child routing cleanup").ConfigureAwait(false);
                    if (route.Engine is { } owned) await JoinWorkerAsync(owned.DisposeAsync().AsTask(), "native child engine cleanup").ConfigureAwait(false);
                    route.Lease.Dispose();
                }
                _children.Clear();
                if (_client is not null) await JoinOwnedAsync(_client.DisposeAsync().AsTask(), "protocol cleanup").ConfigureAwait(false);
            }
            if (_backgroundMonitor is not null) await JoinWorkerAsync(_backgroundMonitor, "background cleanup").ConfigureAwait(false);
            if (_reader is not null) await JoinWorkerAsync(_reader, "reader cleanup").ConfigureAwait(false);
            _passiveMessages?.Writer.TryComplete();
            if (_passiveProjector is not null) await JoinWorkerAsync(_passiveProjector, "retired root projection cleanup").ConfigureAwait(false);
            lock (_noticeGate) { foreach (var lease in _passiveTurns.Values) lease.Dispose(); _passiveTurns.Clear(); }
            _backgroundProjection?.Writer.TryComplete();
            if (_backgroundProjector is not null) await JoinWorkerAsync(_backgroundProjector, "background projection cleanup").ConfigureAwait(false);
            Task[] replies;
            lock (_replyGate) replies = [.. _requestReplies, .. _pendingTurnReplies];
            await JoinWorkerAsync(Task.WhenAll(replies), "interaction cleanup").ConfigureAwait(false);
            lock (_replyGate) { _requestReplies.Clear(); _pendingTurnReplies.Clear(); }
            lock (_noticeGate)
            {
                _pendingRunReady?.TrySetCanceled();
                _pendingTurnAcknowledged?.TrySetCanceled();
                _pendingTurnCompleted?.TrySetCanceled();
                _pendingProviderTurn = null;
                _pendingRunReady = null;
                _pendingTurnAcknowledged = null;
                _pendingTurnCompleted = null;
            }
            lock (_backgroundGate)
            {
                foreach (var lease in _backgroundLeases.Values) lease.Dispose();
                _backgroundLeases.Clear();
                _backgroundTasks = [];
            }
            _backgroundLifetime?.Dispose();
            _backgroundLifetime = null; _backgroundMonitor = null;
            _readerLifetime?.Dispose();
            _readerLifetime = null; _reader = null; _client = null; _messages = null;
            _backgroundProjection = null; _backgroundProjector = null;
            _passiveMessages = null; _passiveProjector = null;
            foreach (var tool in _nativeTools.Values) { tool.CommandLease?.Dispose(); tool.CommandLease = null; }
            if (_runLease is null) { _nativeTools.Clear(); _bridgeCalls.Clear(); }
            if (failures.Count != 0) throw new AggregateException("Owned Codex workers failed during cleanup.", failures);

            async Task JoinWorkerAsync(Task task, string stage)
            {
                try { await JoinOwnedAsync(task, stage).ConfigureAwait(false); }
                catch (Exception ex) when (task.IsCompleted && ex is not AgentDependencyRetentionException) { failures.Add(ex); }
            }
        }
        finally { _closeGate.Release(); }
    }
    public async ValueTask DisposeAsync()
    {
        if (Volatile.Read(ref _disposed) == 2) return;
        Interlocked.Exchange(ref _disposed, 1);
        try
        {
            if (_root is not null) await _ownerLifetime.CancelAsync().ConfigureAwait(false);
            await CloseConnectionAsync().ConfigureAwait(false);
            if (_runFinished is { } finished) await JoinOwnedAsync(finished.Task, "run cleanup").ConfigureAwait(false);
            await JoinGateAsync(_turnGate, "turn cleanup").ConfigureAwait(false);
            await JoinGateAsync(_controlGate, "control cleanup").ConfigureAwait(false);
            await JoinGateAsync(_checkpointGate, "checkpoint cleanup").ConfigureAwait(false);
            await JoinGateAsync(_backgroundQueryGate, "terminal cleanup").ConfigureAwait(false);
            Volatile.Write(ref _disposed, 2);
            _retirementCompleted.TrySetResult();
        }
        catch { Volatile.Write(ref _disposed, 0); throw; }
    }
    private sealed class NativeTool(string callId, string name, JsonElement arguments, long sequence)
    {
        public string CallId { get; } = callId;
        public long Sequence { get; } = sequence;
        public string Name { get; } = name;
        public JsonElement Arguments { get; } = arguments;
        public bool Exposed { get; set; }
        public Lock Gate { get; } = new();
        public AgentRunId? RunId { get; set; }
        public string? ProcessId { get; init; }
        public CodexOwnerLeases.Lease? CommandLease { get; set; }
        public bool Deferred { get; set; }
        public bool ProjectionQueued { get; set; }
        public bool FinalProjected { get; set; }
        public ThreadItem? FinalItem { get; set; }
        public StringBuilder LateOutput { get; } = new();
        public bool OutputTruncated { get; set; }
        public CodexOwnerLeases.Lease? ProjectionLease { get; set; }
        public Channel<string> Output { get; } = Channel.CreateBounded<string>(1024);
        public TaskCompletionSource<AgentToolResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
