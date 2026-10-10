using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using CodeAlta.Agent.Runtime;
using CodeAlta.Codex;

namespace CodeAlta.Agent.Codex;

internal sealed partial class CodexSession(CodexModelProviderRuntimeOptions options, string sessionId) : IAsyncDisposable
{
    private readonly SemaphoreSlim _turnGate = new(1, 1);
    private readonly SemaphoreSlim _closeGate = new(1, 1);
    private readonly ConcurrentDictionary<string, NativeTool> _nativeTools = new(StringComparer.Ordinal);
    private readonly List<Task> _requestReplies = [];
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
        _run = context;
        _interactionLifetime = CancellationTokenSource.CreateLinkedTokenSource(context.ExecutionToken);
    }

    internal async ValueTask EndRunAsync(AgentRunId runId)
    {
        if (_run?.RunId != runId) return;
        if (_readingTurn) await AbortAsync().ConfigureAwait(false);
        _run = null;
        if (_interactionLifetime is { } lifetime)
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            Task[] replies;
            lock (_replyGate) replies = _requestReplies.ToArray();
            await Task.WhenAll(replies).ConfigureAwait(false);
            lifetime.Dispose();
            _interactionLifetime = null;
        }
        _request = null;
    }

    internal async Task<AgentTurnResponse> ExecuteAsync(AgentTurnRequest request,
        Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate,
        Func<AgentTurnSessionUpdate, CancellationToken, ValueTask> onSessionUpdate, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _turnGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            _request = request;
            if (!_readingTurn)
            {
                await BindAsync(request, token).ConfigureAwait(false);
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
                _binding = _binding with { InputPending = true, InputAttemptId = request.RunId.Value };
                await CheckpointAsync(request, token).ConfigureAwait(false);
                _readingTurn = true;
                _turnAcknowledged = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var response = await _client!.TurnStartAsync(new() { ThreadId = _binding.ThreadId, Input = input.ToArray(), ClientUserMessageId = request.RunId.Value,
                    Cwd = request.WorkingDirectory, Model = request.ModelId, Effort = request.ReasoningEffort?.ToString().ToLowerInvariant() }, token).ConfigureAwait(false);
                _turnId = response.Turn.Id;
                _binding = _binding with { Users = users, TurnId = _turnId, BootstrapAcknowledged = true };
                await CheckpointAsync(request, token).ConfigureAwait(false);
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
        var instructions = string.Join("\n\n", new[] { request.SystemMessage, request.DeveloperInstructions }.Where(static text => !string.IsNullOrWhiteSpace(text)));
        var hash = Hash(instructions);
        var canonical = request.CanonicalConversation ?? request.Conversation;
        if (_binding is not null && (_binding.HistoryMessages > canonical.Count || HistoryHash(canonical.Take(_binding.HistoryMessages)) != _binding.HistoryHash))
        {
            await CloseConnectionAsync().ConfigureAwait(false);
            _binding = null;
        }
        if (_client is not null && _binding?.InstructionsHash != hash) await CloseConnectionAsync().ConfigureAwait(false);
        if (_client is not null) return;
        _client = await CodexConnectionFactory.ConnectAsync(options, request.WorkingDirectory, token).ConfigureAwait(false);
        _messages = Channel.CreateBounded<CodexServerMessage>(new BoundedChannelOptions(1024) { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
        _readerLifetime = new();
        _reader = PumpAsync(_client, _messages, _readerLifetime.Token);
        if (_binding is not null)
        {
            var resumed = await _client.ThreadResumeAsync(new() { ThreadId = _binding.ThreadId, DeveloperInstructions = instructions, Cwd = request.WorkingDirectory, Model = request.ModelId }, token).ConfigureAwait(false);
            if (resumed.Thread.CanAcceptDirectInput == false) throw new InvalidOperationException("A native child cannot be resumed as an independent CodeAlta session.");
            _binding = _binding with { InstructionsHash = hash };
        }
        else
        {
            var started = await _client.ThreadStartAsync(new() { DeveloperInstructions = instructions, Cwd = request.WorkingDirectory, Model = request.ModelId, DynamicTools = BridgeTools() }, token).ConfigureAwait(false);
            var trailingUsers = request.Conversation.Reverse().TakeWhile(static message => message.Role == AgentConversationRole.User).Count();
            var prior = canonical.Take(canonical.Count - trailingUsers).ToArray();
            _binding = new() { ThreadId = started.Thread.Id, InstructionsHash = hash, HistoryHash = HistoryHash(prior), HistoryMessages = prior.Length,
                Users = request.Conversation.Count(static message => message.Role == AgentConversationRole.User) - trailingUsers };
        }
        await CheckpointAsync(request, token).ConfigureAwait(false);
    }

    private async Task PumpAsync(CodexClient client, Channel<CodexServerMessage> messages, CancellationToken token)
    {
        Exception? failure = null;
        try
        {
            await foreach (var message in client.Messages.ReadAllAsync(token).ConfigureAwait(false))
            {
                switch (message)
                {
                    case CodexNotification<ItemStartedNotification> started when Owns(started.Parameters.ThreadId):
                        RegisterNativeTool(started.Parameters.TurnId, started.Parameters.Item);
                        break;
                    case CodexNotification<CommandExecutionOutputDeltaNotification> output when Owns(output.Parameters.ThreadId):
                        if (!_nativeTools.TryGetValue(CallId(output.Parameters.TurnId, output.Parameters.ItemId), out var outputTool) ||
                            !outputTool.Output.Writer.TryWrite(output.Parameters.Delta)) throw new IOException("Codex output is unowned or its bounded buffer overflowed.");
                        continue;
                    case CodexNotification<ItemCompletedNotification> completed when Owns(completed.Parameters.ThreadId):
                        CompleteNativeTool(completed.Parameters.TurnId, completed.Parameters.Item);
                        if (completed.Parameters.Item is ThreadItem.DynamicToolCallThreadItem dynamicItem && _bridgeCalls.TryGetValue(CallId(completed.Parameters.TurnId, dynamicItem.Id), out var bridge))
                            bridge.NativeCompleted = true;
                        break;
                    case CodexNotification<TurnCompletedNotification> terminal when Owns(terminal.Parameters.ThreadId):
                        foreach (var pending in _nativeTools.Values.Where(tool => tool.CallId.StartsWith($"codex:{terminal.Parameters.ThreadId}:{terminal.Parameters.Turn.Id}:", StringComparison.Ordinal) && !tool.Completion.Task.IsCompleted))
                        {
                            var ended = new IOException("Codex ended the turn without an observed tool outcome.");
                            pending.Completion.TrySetException(ended);
                            pending.Output.Writer.TryComplete(ended);
                        }
                        break;
                    case CodexUnknownNotification unknown when unknown.Method is "item/started" or "item/completed" or "turn/completed":
                        throw new IOException("Codex sent an unsupported item or terminal contract; execution stopped without replay.");
                }
                var rejection = HandleRequestAsync(message, token);
                if (!rejection.IsCompletedSuccessfully || rejection.Result)
                {
                    lock (_replyGate)
                    {
                        _requestReplies.RemoveAll(static task => task.IsCompleted);
                        if (_requestReplies.Count >= 64) throw new IOException("Too many outstanding Codex interactions.");
                        _requestReplies.Add(ObserveReplyAsync(rejection, messages));
                    }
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
            foreach (var tool in _nativeTools.Values) { tool.Completion.TrySetException(failure); tool.Output.Writer.TryComplete(failure); }
            messages.Writer.TryComplete(failure);
        }
    }

    private async Task ObserveReplyAsync(Task<bool> reply, Channel<CodexServerMessage> messages)
    {
        try { await reply.ConfigureAwait(false); }
        catch (Exception ex)
        {
            messages.Writer.TryComplete(ex);
            if (_readerLifetime is not null) await _readerLifetime.CancelAsync().ConfigureAwait(false);
            if (_client is { } client) await client.DisposeAsync().ConfigureAwait(false);
        }
    }

    private bool Owns(string threadId) => _binding?.ThreadId == threadId;

    private async Task<AgentTurnResponse> ReadSegmentAsync(AgentTurnRequest request,
        Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate,
        Func<AgentTurnSessionUpdate, CancellationToken, ValueTask> onSessionUpdate, CancellationToken token)
    {
        var parts = new List<AgentMessagePart>();
        var ids = new List<string?>();
        await foreach (var message in _messages!.Reader.ReadAllAsync(token).ConfigureAwait(false))
        {
            switch (message)
            {
                case CodexServerRequest<DynamicToolCallParams, DynamicToolCallResponse> dynamicCall when Owns(dynamicCall.Parameters.ThreadId) && dynamicCall.Parameters.TurnId == _turnId:
                    var bridge = _bridgeCalls[CallId(dynamicCall.Parameters.TurnId, dynamicCall.Parameters.CallId)];
                    if (bridge.Exposed) break;
                    bridge.Exposed = true;
                    parts.Add(new AgentMessagePart.ToolCall(bridge.CallId, bridge.Name, bridge.Arguments)); ids.Add(bridge.CallId);
                    return Response(request, parts, ids, true);
                case CodexServerRequest<DynamicToolCallParams, DynamicToolCallResponse> staleCall:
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
                    await onSessionUpdate(new() { Kind = AgentSessionUpdateKind.Info, Message = plan.Parameters.Explanation ?? "Codex plan updated.", Details = JsonSerializer.SerializeToElement(plan.Parameters, CodexJsonSerializerContext.Default.TurnPlanUpdatedNotification) }, token).ConfigureAwait(false); break;
                case CodexNotification<TurnDiffUpdatedNotification> diff when Owns(diff.Parameters.ThreadId) && diff.Parameters.TurnId == _turnId:
                    await onSessionUpdate(new() { Kind = AgentSessionUpdateKind.DiffUpdated, Message = "Codex diff updated.", Details = JsonSerializer.SerializeToElement(diff.Parameters, CodexJsonSerializerContext.Default.TurnDiffUpdatedNotification) }, token).ConfigureAwait(false); break;
                case CodexNotification<ThreadTokenUsageUpdatedNotification> usage when Owns(usage.Parameters.ThreadId):
                    var last = usage.Parameters.TokenUsage.Last;
                    _usage = new(Window: new(last.InputTokens, usage.Parameters.TokenUsage.ModelContextWindow, null),
                        LastOperation: new(Model: request.ModelId, InputTokens: last.InputTokens, OutputTokens: last.OutputTokens, CachedInputTokens: last.CachedInputTokens, ReasoningTokens: last.ReasoningOutputTokens),
                        Source: AgentUsageSource.CodexSessionTokenUsageUpdated, UpdatedAt: DateTimeOffset.UtcNow);
                    break;
                case CodexNotification<TurnCompletedNotification> terminal when Owns(terminal.Parameters.ThreadId) && terminal.Parameters.Turn.Id == _turnId:
                    _readingTurn = false;
                    _binding = _binding! with { InputPending = false, TurnId = null };
                    RecordNativeDeliveries();
                    if (terminal.Parameters.Turn.Status != TurnStatus.Completed)
                        throw new InvalidOperationException(terminal.Parameters.Turn.Error?.Message ?? $"Codex turn {terminal.Parameters.Turn.Status}.");
                    await CheckpointAsync(request, token).ConfigureAwait(false);
                    var result = Response(request, parts, ids, false);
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
        _binding = _binding! with { HistoryHash = HistoryHash(history), HistoryMessages = history.Length };
        return new() { AssistantMessage = assistant, AssistantPartContentIds = ids, RequiresProviderFollowUp = more,
            ProviderSessionId = _binding.ThreadId, ProviderState = JsonSerializer.SerializeToElement(_binding, CodexRuntimeJsonContext.Default.CodexBinding), Usage = _usage };
    }
    private async ValueTask CheckpointAsync(AgentTurnRequest request, CancellationToken token)
    {
        if (request.CommitProviderCheckpoint is { } commit)
            await commit(_binding!.ThreadId, JsonSerializer.SerializeToElement(_binding, CodexRuntimeJsonContext.Default.CodexBinding), token).ConfigureAwait(false);
    }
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
                await AbortAsync().ConfigureAwait(false);
                throw;
            }
        });
    }
    private void RegisterNativeTool(string turnId, ThreadItem item)
    {
        if (NativeItemId(item) is not { } id) return;
        var call = CallId(turnId, id);
        _nativeTools.TryAdd(call, new(call, "codex_native", JsonSerializer.SerializeToElement(item, CodexJsonSerializerContext.Default.ThreadItem)));
    }
    private void CompleteNativeTool(string turnId, ThreadItem item)
    {
        if (NativeItemId(item) is not { } id) return;
        var call = CallId(turnId, id);
        if (!_nativeTools.TryGetValue(call, out var tool)) throw new IOException("Codex completed an unowned native tool.");
        var success = item switch { ThreadItem.CommandExecutionThreadItem command => command.Status == CommandExecutionStatus.Completed && command.ExitCode is null or 0,
            ThreadItem.FileChangeThreadItem files => files.Status == PatchApplyStatus.Completed,
            ThreadItem.McpToolCallThreadItem mcp => mcp.Status == McpToolCallStatus.Completed, _ => true };
        var text = item is ThreadItem.CommandExecutionThreadItem commandItem ? commandItem.AggregatedOutput ?? "" : JsonSerializer.Serialize(item, CodexJsonSerializerContext.Default.ThreadItem);
        tool.Completion.TrySetResult(new(success, [new AgentToolResultItem.Text(text)], success ? null : "Codex tool failed or was declined."));
        tool.Output.Writer.TryComplete();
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
    private static CodexBinding? ReadBinding(JsonElement? state) => state is { ValueKind: JsonValueKind.Object } value ? value.Deserialize(CodexRuntimeJsonContext.Default.CodexBinding) : null;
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
        _turnAcknowledged?.TrySetCanceled();
        try
        {
            if (_client is not null && _binding is not null && _turnId is not null)
                await _client.TurnInterruptAsync(new() { ThreadId = _binding.ThreadId, TurnId = _turnId }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or CodexRpcException or ObjectDisposedException) { }
        await CloseConnectionAsync().ConfigureAwait(false);
        _readingTurn = false;
        _turnId = null;
    }
    private async Task CloseConnectionAsync()
    {
        await _closeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_client is not null) await _client.DisposeAsync().ConfigureAwait(false);
            if (_readerLifetime is not null) await _readerLifetime.CancelAsync().ConfigureAwait(false);
            if (_reader is not null) await _reader.ConfigureAwait(false);
            Task[] replies;
            lock (_replyGate) replies = _requestReplies.ToArray();
            await Task.WhenAll(replies).ConfigureAwait(false);
            lock (_replyGate) _requestReplies.Clear();
            _readerLifetime?.Dispose();
            _readerLifetime = null; _reader = null; _client = null; _messages = null;
            _nativeTools.Clear();
            _bridgeCalls.Clear();
        }
        finally { _closeGate.Release(); }
    }
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await AbortAsync().ConfigureAwait(false);
    }
    private sealed class NativeTool(string callId, string name, JsonElement arguments)
    {
        public string CallId { get; } = callId;
        public string Name { get; } = name;
        public JsonElement Arguments { get; } = arguments;
        public bool Exposed { get; set; }
        public Channel<string> Output { get; } = Channel.CreateBounded<string>(1024);
        public TaskCompletionSource<AgentToolResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
