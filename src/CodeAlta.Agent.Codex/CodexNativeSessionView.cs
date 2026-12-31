using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Threading.Channels;
using CodeAlta.Agent.Runtime;
using CodeAlta.Agent.Runtime.Tools;

namespace CodeAlta.Agent.Codex;

internal sealed class CodexNativeSessionView(AgentNativeSessionBinding binding, CodexSession engine,
    AgentProviderSessionContext context, AgentNativeChildHost host) : IAgentNativeSessionView, IAgentTargetedAbortProvider, IAgentBackgroundTaskProvider
{
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _canonicalGate = new(1, 1);
    private readonly SemaphoreSlim _journalGate = new(1, 1);
    private readonly Dictionary<(AgentContentKind, string), AgentSecretTextStream> _streams = [];
    private readonly Channel<string> _turns = Channel.CreateBounded<string>(64);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly List<AgentConversationMessage> _conversation = AgentSession.ReplayConversation(context.History, context.State, normalizeMissingResults: false);
    private readonly HashSet<string> _completedTurns = context.History.OfType<AgentActivityEvent>()
        .Where(item => item.Kind == AgentActivityKind.Turn && item.Phase is AgentActivityPhase.Completed or AgentActivityPhase.Failed or AgentActivityPhase.Canceled)
        .Select(item => item.ActivityId).ToHashSet(StringComparer.Ordinal);
    private Action<AgentEvent>? _subscribers;
    private (AgentRunId RunId, string TurnId)? _activeRun;
    private Task? _projector;
    private IDisposable? _registration;
    private IDisposable? _backgroundRegistration;
    private AgentSessionState _state = AgentSession.RebuildLoadedToolsState(context.State, context.History);

    public AgentNativeSessionBinding Binding => binding;
    public bool CanControl => !_lifetime.IsCancellationRequested && engine.IsConnected;
    public ModelProviderId ProviderId => context.ProviderId;
    public string SessionId => binding.SessionId;
    public string? WorkspacePath => binding.WorkingDirectory;
    public IReadOnlyList<AgentBackgroundTask> BackgroundTasks => engine.BackgroundTasks;
    public Task<bool> StopBackgroundTaskAsync(string taskId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        return CanControl ? engine.StopBackgroundTaskAsync(taskId, cancellationToken) : Task.FromResult(false);
    }

    internal void Start()
    {
        _backgroundRegistration = engine.OnBackgroundTasksChanged((tasks, ended) =>
            Publish([new AgentBackgroundTasksEvent(ProviderId, SessionId, DateTimeOffset.UtcNow, tasks, ended)]));
        Publish([new AgentBackgroundTasksEvent(ProviderId, SessionId, DateTimeOffset.UtcNow, engine.BackgroundTasks, [])]);
        _projector = ProjectAsync();
        _registration = engine.OnProviderTurn(() =>
        {
            if (engine.PendingProviderTurn is { } turn && !_turns.Writer.TryWrite(turn))
                _turns.Writer.TryComplete(new IOException("The native child turn queue overflowed."));
        });
    }

    internal AgentTurnRequest RequestCheckpoint() => new()
    {
        ProviderId = ProviderId, Provider = context.Provider, SessionId = SessionId, RunId = new("checkpoint"), Conversation = [], Tools = [], State = _state,
        CommitProviderCheckpoint = CheckpointAsync,
    };

    private async ValueTask CheckpointAsync(string threadId, JsonElement state, CancellationToken token)
    {
        await _journalGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var candidate = _state with { ProviderSessionId = threadId, ProviderState = state, UpdatedAt = DateTimeOffset.UtcNow };
            await context.Store.UpsertStateAsync(candidate, token).ConfigureAwait(false);
            _state = candidate;
        }
        finally { _journalGate.Release(); }
    }

    private async Task ProjectAsync()
    {
        try
        {
            await foreach (var turnId in _turns.Reader.ReadAllAsync(_lifetime.Token).ConfigureAwait(false))
            {
                if (_completedTurns.Contains(RunId(turnId).Value)) continue;
                await ProjectTurnAsync(turnId, _lifetime.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            engine.QuarantineNativeProjection(ex);
            await _lifetime.CancelAsync().ConfigureAwait(false);
            try { await AppendAsync([new AgentErrorEvent(ProviderId, SessionId, DateTimeOffset.UtcNow, "Native child projection stopped; uncertain host effects will not be retried.", ex)], CancellationToken.None).ConfigureAwait(false); }
            catch (Exception diagnosticFailure) { throw new AggregateException(ex, diagnosticFailure); }
        }
    }

    private async Task ProjectTurnAsync(string turnId, CancellationToken token)
    {
        // Rebuild the registry for each native turn, preserving additions within that turn.
        var runId = RunId(turnId);
        using var execution = CancellationTokenSource.CreateLinkedTokenSource(token);
        var options = host.PrepareTurnAsync is { } prepare
            ? await prepare(binding, runId, execution.Token).ConfigureAwait(false)
            : await host.PrepareAsync(binding, execution.Token).ConfigureAwait(false);
        var workers = new List<Task>();
        Exception? workerFailure = null;
        Exception? failure = null;
        var phase = AgentActivityPhase.Completed;
        try
        {
            var policy = new AgentSessionToolPolicy(options, binding.WorkingDirectory, context.SecretMasker);
            var definitions = options.PrepareNativeToolsAsync is { } restore
                ? await restore(_state.LoadedTools, execution.Token).ConfigureAwait(false) : options.Tools ?? [];
            var available = policy.Prepare(definitions);
            var tools = await policy.CreateRunToolsAsync(SessionId, AgentToolBridge.CreateDefinitionMap(available), native: true, execution.Token).ConfigureAwait(false);
            engine.AttachRun(new(SessionId, runId, async (request, ct) =>
            {
                if (context.SecretMasker is { } masker)
                {
                    var masked = (AgentPermissionRequest)masker.MaskEvents([request])[0];
                    request = masked with { SessionId = request.SessionId, ProviderId = request.ProviderId, RunId = request.RunId, InteractionId = request.InteractionId };
                }
                await AppendAsync([request], ct).ConfigureAwait(false);
                return await options.OnPermissionRequest(request, ct).ConfigureAwait(false);
            }, options.OnUserInputRequest is { } ask ? async (request, ct) =>
            {
                await AppendAsync([request], ct).ConfigureAwait(false);
                return await ask(request, ct).ConfigureAwait(false);
            } : null, ProviderInitiated: true) { RunTools = tools, ExecutionToken = execution.Token });
            lock (_gate) _activeRun = (runId, turnId);
            await AppendAsync([new AgentActivityEvent(ProviderId, SessionId, DateTimeOffset.UtcNow, runId, AgentActivityKind.Turn, AgentActivityPhase.Started,
                runId.Value, null, "Codex native child", null), new AgentSessionUpdateEvent(ProviderId, SessionId, DateTimeOffset.UtcNow, runId, AgentSessionUpdateKind.Started, "Native child turn started.")], token).ConfigureAwait(false);
            while (true)
            {
                await _journalGate.WaitAsync(token).ConfigureAwait(false);
                AgentConversationMessage[] snapshot;
                try { snapshot = _conversation.ToArray(); } finally { _journalGate.Release(); }
                var request = RequestCheckpoint() with { RunId = runId, WorkingDirectory = binding.WorkingDirectory, ModelId = options.Model,
                    Conversation = snapshot, Tools = available, State = _state };
                var response = await engine.ExecuteAsync(request, async (delta, ct) =>
                {
                    var item = delta.IsDraft == false
                        ? (AgentEvent)new AgentContentCompletedEvent(ProviderId, SessionId, DateTimeOffset.UtcNow, runId, delta.Kind, delta.ContentId ?? runId.Value, null, delta.Text, delta.Details)
                        : new AgentContentDeltaEvent(ProviderId, SessionId, DateTimeOffset.UtcNow, runId, delta.Kind, delta.ContentId ?? runId.Value, null, delta.Text, delta.Details);
                    await AppendAsync([item], ct).ConfigureAwait(false);
                }, (update, ct) => AppendAsync([new AgentSessionUpdateEvent(ProviderId, SessionId, DateTimeOffset.UtcNow, runId, update.Kind, update.Message, update.Details)], ct), execution.Token).ConfigureAwait(false);
                if (response.Usage is { } usage) await PersistUsageAsync(usage, runId, token).ConfigureAwait(false);
                var events = new List<AgentEvent>();
                var knownCalls = snapshot.SelectMany(message => message.Parts).OfType<AgentMessagePart.ToolCall>().Select(call => call.CallId).ToHashSet(StringComparer.Ordinal);
                var assistant = response.AssistantMessage with { Parts = response.AssistantMessage.Parts.Where(part => part is not AgentMessagePart.ToolCall call || !knownCalls.Contains(call.CallId)).ToArray() };
                if (assistant.Parts.Count != 0)
                {
                    assistant = CodexSession.JournalMessage(assistant, context.SecretMasker);
                    events.Add(new AgentRawEvent(ProviderId, SessionId, DateTimeOffset.UtcNow, "local.assistantMessage", SerializeMessage(assistant), runId));
                    for (var i = 0; i < response.AssistantMessage.Parts.Count; i++)
                    {
                        var part = response.AssistantMessage.Parts[i];
                        var id = response.AssistantPartContentIds?[i] ?? runId.Value + ":" + i;
                        if (part is AgentMessagePart.Text text) events.Add(new AgentContentCompletedEvent(ProviderId, SessionId, DateTimeOffset.UtcNow, runId, AgentContentKind.Assistant, id!, null, context.SecretMasker?.MaskText(text.Value) ?? text.Value));
                        if (part is AgentMessagePart.Reasoning reasoning) events.Add(new AgentContentCompletedEvent(ProviderId, SessionId, DateTimeOffset.UtcNow, runId, AgentContentKind.Reasoning, id!, null, context.SecretMasker?.MaskText(reasoning.Value) ?? reasoning.Value ?? ""));
                    }
                    await AppendMessageAsync(assistant, events, token).ConfigureAwait(false);
                }
                foreach (var call in response.AssistantMessage.Parts.OfType<AgentMessagePart.ToolCall>())
                    workers.Add(SuperviseToolAsync(call, tools));
                if (!response.RequiresProviderFollowUp) break;
            }
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (workerFailure is null && engine.NativeTurnSettled(turnId))
        {
            phase = engine.NativeTurnFailed ? AgentActivityPhase.Failed : AgentActivityPhase.Canceled;
            if (phase == AgentActivityPhase.Failed) await AppendAsync([new AgentErrorEvent(ProviderId, SessionId, DateTimeOffset.UtcNow, ex.Message, ex, runId)], token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) { failure = workerFailure ?? ex; phase = workerFailure is null ? AgentActivityPhase.Canceled : AgentActivityPhase.Failed; }
        catch (Exception ex) { failure = workerFailure ?? ex; phase = AgentActivityPhase.Failed; }
        finally
        {
            await execution.CancelAsync().ConfigureAwait(false);
            await CleanupAsync(() => Task.WhenAll(workers)).ConfigureAwait(false);
            if (host.TurnClosedAsync is { } close) await CleanupAsync(() => close(binding, runId)).ConfigureAwait(false);
            await CleanupAsync(() => engine.EndRunAsync(runId).AsTask()).ConfigureAwait(false);
            await CleanupAsync(async () =>
            {
                await AppendAsync([new AgentActivityEvent(ProviderId, SessionId, DateTimeOffset.UtcNow, runId, AgentActivityKind.Turn, phase, runId.Value, null, "Codex native child", null),
                    new AgentSessionUpdateEvent(ProviderId, SessionId, DateTimeOffset.UtcNow, runId, AgentSessionUpdateKind.Idle, "Native child turn settled.")], CancellationToken.None).ConfigureAwait(false);
                _completedTurns.Add(runId.Value);
                engine.MarkNativeViewTurnSettled(turnId);
            }).ConfigureAwait(false);
            lock (_gate) _activeRun = null;
        }
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();

        async Task SuperviseToolAsync(AgentMessagePart.ToolCall call, AgentRunTools tools)
        {
            // An interrupted turn cancels host effects immediately. A native item that already
            // completed can still be draining output and must commit its result before Idle.
            var completion = engine.NativeToolCompletion(call.CallId);
            using var projection = completion is null ? null : CancellationTokenSource.CreateLinkedTokenSource(token);
            using var interruption = projection is null ? default : execution.Token.Register(() =>
            {
                if (!completion!.IsCompletedSuccessfully) projection.Cancel();
            });
            try { await ProjectToolAsync(call, runId, tools, projection?.Token ?? execution.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (execution.IsCancellationRequested && workerFailure is null) { }
            catch (Exception ex)
            {
                if (Interlocked.CompareExchange(ref workerFailure, ex, null) is null)
                {
                    engine.QuarantineNativeProjection(ex);
                    var interrupt = engine.InterruptNativeViewAsync(runId, turnId, CancellationToken.None);
                    await execution.CancelAsync().ConfigureAwait(false);
                    try { await interrupt.ConfigureAwait(false); }
                    catch (Exception cleanupFailure) { throw new AggregateException(ex, cleanupFailure); }
                }
                throw;
            }
        }
        async Task CleanupAsync(Func<Task> cleanup)
        {
            try { await cleanup().ConfigureAwait(false); }
            catch (Exception ex)
            {
                phase = AgentActivityPhase.Failed;
                failure = failure is null ? workerFailure ?? ex : new AggregateException(failure, ex);
                engine.QuarantineNativeProjection(failure);
            }
        }
    }

    private async Task ProjectToolAsync(AgentMessagePart.ToolCall call, AgentRunId run, AgentRunTools tools, CancellationToken token)
    {
        await AppendAsync([new AgentActivityEvent(ProviderId, SessionId, DateTimeOffset.UtcNow, run, AgentActivityKind.ToolCall, AgentActivityPhase.Started, call.CallId, null, call.Name, null, call.Arguments)], token).ConfigureAwait(false);
        await engine.BeforeToolAsync(call, token).ConfigureAwait(false);
        var definition = engine.ResolveTool(call);
        AgentToolResult result;
        try
        {
            result = await definition.Handler(new(ProviderId, SessionId, call.CallId, call.Name, call.Arguments, (progress, ct) =>
                AppendAsync([new AgentContentDeltaEvent(ProviderId, SessionId, DateTimeOffset.UtcNow, run, AgentContentKind.CommandOutput, call.CallId + ":output", call.CallId, progress.Delta, progress.Details)], ct)) { RunTools = tools }, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result = new(false, [new AgentToolResultItem.Text(ex.Message)], ex.Message) { Origin = engine.FailureOrigin(call.CallId, ex) };
        }
        var items = new List<AgentToolResultItem>();
        foreach (var item in result.Items)
            items.Add(item is AgentToolResultItem.LocalImage image
                ? new AgentToolResultItem.Image(Convert.ToBase64String(await File.ReadAllBytesAsync(image.Path, token).ConfigureAwait(false)), image.MediaType)
                : item);
        result = result with { Items = items };
        result = context.SecretMasker?.MaskResult(result) ?? result;
        var message = new AgentConversationMessage(AgentConversationRole.Tool, [new AgentMessagePart.ToolResult(call.CallId, result)]);
        await AppendMessageAsync(message, [new AgentRawEvent(ProviderId, SessionId, DateTimeOffset.UtcNow, "local.toolMessage", SerializeMessage(message), run),
            new AgentActivityEvent(ProviderId, SessionId, DateTimeOffset.UtcNow, run, AgentActivityKind.ToolCall, result.Success ? AgentActivityPhase.Completed : AgentActivityPhase.Failed, call.CallId, null, call.Name, result.Error)], token, (run, tools)).ConfigureAwait(false);
        // Only a committed observed result can cross the reply boundary.
        await engine.AfterToolAsync(call, result, token).ConfigureAwait(false);
    }

    private async ValueTask AppendMessageAsync(AgentConversationMessage message, List<AgentEvent> events, CancellationToken token,
        (AgentRunId Id, AgentRunTools Tools)? toolRun = null)
    {
        await _canonicalGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await _journalGate.WaitAsync(token).ConfigureAwait(false);
            AgentConversationMessage[] snapshot;
            try
            {
                // The following conversation checkpoint persists the updated state before replying to Codex.
                var candidate = _state;
                if (toolRun is { } run && AgentSession.TakeToolLoadEvent(run.Tools, ProviderId, SessionId, run.Id, ref candidate) is { } load)
                    events.Add(load);
                await context.Store.AppendEventsAsync(context.Provider.ProtocolFamily, context.Provider.ProviderKey, SessionId, events, token).ConfigureAwait(false);
                _state = candidate;
                _conversation.Add(message);
                snapshot = _conversation.ToArray();
            }
            finally { _journalGate.Release(); }
            await engine.CommitConversationAsync(snapshot, token).ConfigureAwait(false);
            Publish(events);
        }
        finally { _canonicalGate.Release(); }
    }

    private async ValueTask AppendAsync(IReadOnlyList<AgentEvent> events, CancellationToken token)
    {
        await _journalGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (context.SecretMasker is { IsEmpty: false } masker)
                events = events.Select(item => MaskEvent(item, masker)).ToArray();
            await context.Store.AppendEventsAsync(context.Provider.ProtocolFamily, context.Provider.ProviderKey, SessionId, events, token).ConfigureAwait(false);
        }
        finally { _journalGate.Release(); }
        Publish(events);
    }

    private AgentEvent MaskEvent(AgentEvent item, AgentSecretMasker masker)
    {
        switch (item)
        {
            case AgentContentDeltaEvent delta:
                var key = (delta.Kind, delta.ContentId);
                if (!_streams.TryGetValue(key, out var stream)) _streams[key] = stream = masker.CreateStream();
                return delta with { Delta = stream.Write(delta.Delta), Details = masker.MaskElement(delta.Details) };
            case AgentContentCompletedEvent content:
                return content with { Content = masker.MaskText(content.Content), Details = masker.MaskElement(content.Details) };
            case AgentActivityEvent activity:
                return activity with { Message = masker.MaskText(activity.Message), Details = masker.MaskElement(activity.Details) };
            case AgentSessionUpdateEvent update:
                if (update.Kind == AgentSessionUpdateKind.Idle) _streams.Clear();
                return update with { Message = masker.MaskText(update.Message), Details = masker.MaskElement(update.Details) };
            case AgentErrorEvent error:
                return new AgentErrorEvent(error.ProviderId, error.SessionId, error.Timestamp, masker.MaskText(error.Message),
                    masker.MaskException(error.Exception), error.RunId);
            default:
                return item;
        }
    }

    private async Task PersistUsageAsync(AgentSessionUsage usage, AgentRunId run, CancellationToken token)
    {
        var events = new AgentEvent[] { new AgentSessionUpdateEvent(ProviderId, SessionId, DateTimeOffset.UtcNow, run,
            AgentSessionUpdateKind.UsageUpdated, "Native child usage updated.", Usage: usage) };
        await _journalGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await context.Store.AppendEventsAsync(context.Provider.ProtocolFamily, context.Provider.ProviderKey, SessionId, events, token).ConfigureAwait(false);
            var candidate = _state with { Usage = usage, UpdatedAt = DateTimeOffset.UtcNow };
            await context.Store.UpsertStateAsync(candidate, token).ConfigureAwait(false);
            await context.Store.UpsertSessionAsync(context.Summary with { Usage = usage, UpdatedAt = candidate.UpdatedAt }, token).ConfigureAwait(false);
            _state = candidate;
        }
        finally { _journalGate.Release(); }
        Publish(events);
    }

    private void Publish(IReadOnlyList<AgentEvent> events)
    {
        Action<AgentEvent>? subscribers;
        lock (_gate) subscribers = _subscribers;
        foreach (var item in events)
            foreach (Action<AgentEvent> handler in subscribers?.GetInvocationList() ?? [])
                try { handler(item); } catch { }
    }

    internal void PublishBackground(IReadOnlyList<AgentEvent> events) => Publish(events);

    private static JsonElement SerializeMessage(AgentConversationMessage message)
        => JsonSerializer.SerializeToElement(message, AgentJsonSerializerContext.Default.AgentConversationMessage);
    private AgentRunId RunId(string turnId) => new($"codex:{binding.ThreadId}:{turnId}");
    public Task<AgentRunId> SendAsync(AgentSendOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException("Native children accept input only through their native parent.");
    public Task<AgentRunId> SteerAsync(AgentSteerOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException("Native child views cannot be steered directly.");
    public Task CompactAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException("Native child views cannot be compacted directly.");
    public async Task AbortAsync(CancellationToken cancellationToken = default)
    {
        AgentRunId? run;
        lock (_gate) run = _activeRun?.RunId;
        if (run is { } active) await AbortRunAsync(active, cancellationToken).ConfigureAwait(false);
    }
    public Task<AgentTargetedAbortOutcome> AbortRunAsync(AgentRunId expectedRunId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedRunId.Value);
        cancellationToken.ThrowIfCancellationRequested();
        string turnId;
        lock (_gate)
        {
            if (_activeRun is not { } active || active.RunId != expectedRunId)
                return Task.FromResult(AgentTargetedAbortOutcome.TargetNotActive);
            turnId = active.TurnId;
        }
        return engine.InterruptNativeViewAsync(expectedRunId, turnId, cancellationToken);
    }
    public Task<IReadOnlyList<AgentEvent>> GetHistoryAsync(CancellationToken cancellationToken = default) => context.Store.ReadEventsAsync(SessionId, cancellationToken);
    public IDisposable Subscribe(Action<AgentEvent> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        lock (_gate) _subscribers += handler;
        return new Subscription(() => { lock (_gate) _subscribers -= handler; });
    }
    public async IAsyncEnumerable<AgentEvent> StreamEventsAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var events = Channel.CreateBounded<AgentEvent>(1024);
        using var registration = Subscribe(item => { if (!events.Writer.TryWrite(item)) events.Writer.TryComplete(new IOException("The native view subscriber buffer overflowed; reload history.")); });
        await foreach (var item in events.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false)) yield return item;
    }
    // A host detaches its view; only the original owner shuts down projection and native work.
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    internal async Task ShutdownAsync()
    {
        _registration?.Dispose();
        _backgroundRegistration?.Dispose();
        await _lifetime.CancelAsync().ConfigureAwait(false);
        _turns.Writer.TryComplete();
        if (_projector is { } projector) await projector.ConfigureAwait(false);
    }
    private sealed class Subscription(Action release) : IDisposable
    {
        private int _disposed;
        public void Dispose() { if (Interlocked.Exchange(ref _disposed, 1) == 0) release(); }
    }
}
