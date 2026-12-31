using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using CodeAlta.Agent.Runtime;
using CodeAlta.Codex;
using NativeThread = CodeAlta.CodexAppServer.Protocol.Thread;

namespace CodeAlta.Agent.Codex;

internal sealed partial class CodexSession
{
    private readonly ConcurrentDictionary<string, ChildRoute> _children = new(StringComparer.Ordinal);
    private readonly Lock _childGate = new();
    private readonly SemaphoreSlim _childRestoreGate = new(1, 1);
    private Turn? _resumedTurn;
    private NativeTool[]? _resumedNativeCalls;
    private readonly HashSet<string> _recoveredChildTurns = new(StringComparer.Ordinal);
    private readonly HashSet<string> _recoveredChildItems = new(StringComparer.Ordinal);
    private Exception? _nativeProjectionFailure;

    internal Task? NativeToolCompletion(string callId)
        => !_bridgeCalls.ContainsKey(callId) && _nativeTools.TryGetValue(callId, out var tool) ? tool.Completion.Task : null;

    internal void QuarantineNativeProjection(Exception failure)
    {
        if (_root is null) throw new InvalidOperationException("Only a native child projection can be quarantined.");
        lock (_noticeGate)
        {
            _nativeProjectionFailure ??= failure;
            _attachmentRetired = true;
            _pendingRunReady?.TrySetCanceled();
            _pendingTurnAcknowledged?.TrySetCanceled();
            _pendingProviderTurn = null;
        }
    }

    private bool IsRecoveredChildItem(string turn, string? item)
    {
        lock (_noticeGate) return _recoveredChildTurns.Contains(turn) || item is not null && _recoveredChildItems.Contains(turn + ":" + item);
    }

    internal void MarkNativeViewTurnSettled(string turn)
    {
        lock (_noticeGate) _recoveredChildTurns.Add(turn);
    }

    private bool RouteRecoveredChildNotification(CodexServerMessage message)
    {
        if (_root is null || message is CodexServerRequest<DynamicToolCallParams, DynamicToolCallContentItems>
            or CodexServerRequest<CommandExecutionRequestApprovalParams, CommandExecutionRequestApprovalResponse>
            or CodexServerRequest<FileChangeRequestApprovalParams, FileChangeRequestApprovalResponse>
            or CodexServerRequest<PermissionsRequestApprovalParams, PermissionsRequestApprovalResponse>
            or CodexServerRequest<ToolRequestUserInputParams, ToolRequestUserInputResponse>
            or CodexServerRequest<McpServerElicitationRequestParams, McpServerElicitationRequestResponse>) return false;
        // Server requests always keep their single explicit reply path, even for a reconciled turn.
        var turn = message switch
        {
            CodexNotification<TurnStartedNotification> started => started.Parameters.Turn.Id,
            CodexNotification<TurnCompletedNotification> completed => completed.Parameters.Turn.Id,
            _ => message.RawParameters.ValueKind == JsonValueKind.Object && message.RawParameters.TryGetProperty("turnId", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null,
        };
        if (turn is null) return false;
        var item = message switch
        {
            CodexNotification<ItemStartedNotification> started => ItemIdentity(started.Parameters.Item),
            CodexNotification<ItemCompletedNotification> completed => ItemIdentity(completed.Parameters.Item),
            _ => message.RawParameters.ValueKind == JsonValueKind.Object && message.RawParameters.TryGetProperty("itemId", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null,
        };
        // Retained terminals keep their background projector regardless of conversation replay.
        if (message is CodexNotification<CommandExecutionOutputDeltaNotification> output && _nativeTools.TryGetValue(CallId(turn, output.Parameters.ItemId), out var tool) && tool.Deferred) return false;
        if (message is CodexNotification<ItemCompletedNotification> && item is not null && _nativeTools.TryGetValue(CallId(turn, item), out var finishing) && finishing.Deferred) return false;
        return IsRecoveredChildItem(turn, item);
    }

    private async Task DrainQuarantinedChildAsync(ChildRoute route, CancellationToken token)
    {
        await foreach (var message in route.Input.Reader.ReadAllAsync(token).ConfigureAwait(false))
            if (DenyUnownedAsync(message) is { } denial) await denial.ConfigureAwait(false);
    }
    private string ChildId(string threadId) => "codex-" + Hash(OwnerId + "\n" + threadId)[..32].ToLowerInvariant();

    private bool RouteChild(CodexServerMessage message)
    {
        if (_root is not null) return false;
        ObserveSpawnProof(message);
        var id = MessageThreadId(message);
        if (id is null || Owns(id) || message is CodexNotification<ThreadStartedNotification> started && started.Parameters.Thread.ParentThreadId is null) return false;
        if (_binding is null) throw new IOException("Native child traffic arrived before its root binding.");
        var route = GetChildRoute(id);
        if (!route.Input.Writer.TryWrite(message)) throw new IOException("The Codex native child buffer overflowed; effects remain paused.");
        return true;
    }

    private ChildRoute GetChildRoute(string id)
    {
        lock (_childGate)
        {
            if (_children.TryGetValue(id, out var route)) return route;
            if (_children.Count >= 128) throw new IOException("Too many native child threads for one owned process.");
            // Admission retains the owner before asynchronous ancestry reads or host attachment.
            route = new(id, Leases.Acquire(CodexOwnerLeases.Kind.Descendant));
            _children.TryAdd(id, route);
            route.Work = DiscoverChildAsync(route);
            return route;
        }
    }

    private void ObserveSpawnProof(CodexServerMessage message)
    {
        var item = message switch
        {
            CodexNotification<ItemStartedNotification> started => (started.Parameters.ThreadId, started.Parameters.TurnId, started.Parameters.Item),
            CodexNotification<ItemCompletedNotification> completed => (completed.Parameters.ThreadId, completed.Parameters.TurnId, completed.Parameters.Item),
            _ => default,
        };
        if (item.Item3 is not ThreadItem.SubAgentActivityThreadItem { Kind: SubAgentActivityKind.Started } spawn || _binding is null) return;
        var route = GetChildRoute(spawn.AgentThreadId);
        var proof = new SpawnProof(item.Item1, item.Item2);
        lock (route.Gate)
        {
            if (route.Spawn.Task.IsCompletedSuccessfully && route.Spawn.Task.Result != proof)
                throw new IOException("Codex changed a child's spawning identity.");
            route.Spawn.TrySetResult(proof);
        }
    }

    private async Task DiscoverChildAsync(ChildRoute route)
    {
        var token = _ownerLifetime.Token;
        try
        {
            var native = (await _client!.ThreadReadAsync(new() { ThreadId = route.ThreadId }, token).ConfigureAwait(false)).Thread;
            var root = (await _client.ThreadReadAsync(new() { ThreadId = _binding!.ThreadId }, token).ConfigureAwait(false)).Thread;
            await VerifyAncestryAsync(native, root, token).ConfigureAwait(false);
            route.Verified = true;
            ChildRoute? parent = native.ParentThreadId == root.Id ? null : GetChildRoute(native.ParentThreadId!);
            if (parent is not null) await parent.Ready.Task.WaitAsync(token).ConfigureAwait(false);
            var persisted = _binding.Children.SingleOrDefault(child => child.ThreadId == route.ThreadId);
            var binding = new AgentNativeSessionBinding
            {
                SessionId = ChildId(native.Id), RootOwnerId = OwnerId, RootSessionId = sessionId, RootThreadId = root.Id, NativeSessionId = root.SessionId,
                ParentSessionId = parent is null ? sessionId : ChildId(native.ParentThreadId!), ParentThreadId = native.ParentThreadId!, ParentTurnId = persisted?.ParentTurnId,
                ThreadId = native.Id, ProviderKey = _persistence!.Provider.ProviderKey, WorkingDirectory = native.Cwd,
                RootWorkingDirectory = persisted?.RootWorkingDirectory ?? _persistence.Summary.WorkingDirectory,
            };
            if (persisted is not null && persisted != binding) throw new IOException("Native child ancestry or workspace no longer matches its durable owner.");
            await SaveChildBindingAsync(binding, token).ConfigureAwait(false);
            if (binding.ParentTurnId is null)
            {
                // Read the parent's native history; do not infer the turn from the root or a clock.
                await FindSpawnProofAsync(route, binding.ParentThreadId, token).ConfigureAwait(false);
                var proof = await route.Spawn.Task.WaitAsync(token).ConfigureAwait(false);
                if (proof.ParentThreadId != binding.ParentThreadId) throw new IOException("The spawning event belongs to a different parent.");
                binding = binding with { ParentTurnId = proof.TurnId };
                await SaveChildBindingAsync(binding, token).ConfigureAwait(false);
            }
            var host = _persistence.Options.NativeChildren ?? throw new InvalidOperationException("No child-scoped host is available; native host effects remain disabled.");
            var childOptions = await host.PrepareAsync(binding, token).ConfigureAwait(false);
            var summary = await _persistence.Store.GetSessionSummaryAsync(binding.SessionId, token).ConfigureAwait(false)
                ?? new AgentSessionSummary { SessionId = binding.SessionId, ProviderId = _persistence.ProviderId, ProtocolFamily = _persistence.Provider.ProtocolFamily,
                    ProviderKey = binding.ProviderKey, WorkingDirectory = binding.WorkingDirectory, ParentSessionId = binding.ParentSessionId,
                    CreatedBySessionId = binding.ParentSessionId, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
            summary = summary with { NativeBinding = binding };
            await _persistence.Store.UpsertSessionAsync(summary, token).ConfigureAwait(false);
            var state = await _persistence.Store.GetStateAsync(binding.SessionId, token).ConfigureAwait(false)
                ?? new AgentSessionState { SessionId = binding.SessionId, ProviderKey = binding.ProviderKey, ProtocolFamily = summary.ProtocolFamily, ProviderSessionId = binding.ThreadId, UpdatedAt = DateTimeOffset.UtcNow };
            var history = await _persistence.Store.ReadEventsAsync(binding.SessionId, token).ConfigureAwait(false);
            var canonical = AgentSession.ReplayConversation(history, state, normalizeMissingResults: false);
            // Recovery can start a terminal monitor and acquire leases before a view exists.
            var child = route.Engine = new CodexSession(options, binding.SessionId, OwnerId, this) { _client = _client, _binding = ReadBinding(state.ProviderState) ??
                new() { OwnerId = OwnerId, ThreadId = binding.ThreadId, InstructionsHash = _binding.InstructionsHash, DeveloperInstructions = _binding.DeveloperInstructions,
                    HistoryHash = HistoryHash(canonical), HistoryMessages = canonical.Count, BootstrapAcknowledged = true } };
            var context = new AgentProviderSessionContext(_persistence.ProviderId, _persistence.Provider, summary, state, history, _persistence.Store, childOptions)
                { SecretMasker = _persistence.SecretMasker };
            child._persistence = context;
            var recovered = await child.RecoverAsync(context, child._binding!, token).ConfigureAwait(false);
            context = context with { State = recovered.State, History = recovered.History };
            var view = route.View = new CodexNativeSessionView(binding, child, context, host);
            child._persistence = context with { PublishEvents = view.PublishBackground };
            await child.UpdateBindingAsync(static value => value, view.RequestCheckpoint(), token).ConfigureAwait(false);
            // A failed host attachment must not wake up the native child.
            if (host.AttachedAsync is { } attach) await attach(view, summary, token).ConfigureAwait(false);
            // Routing is already registered. Resume parents first and never create or prompt a child.
            var resumed = await _client.ThreadResumeAsync(new() { ThreadId = binding.ThreadId }, token).ConfigureAwait(false);
            if (resumed.Thread.Id != binding.ThreadId || resumed.Thread.ParentThreadId != binding.ParentThreadId || resumed.Thread.SessionId != binding.NativeSessionId)
                throw new IOException("Codex resumed a different native child.");
            child._messages = ChannelForRecovery();
            child.StartBackgroundProjection();
            child._readerLifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            var active = resumed.Thread.Turns.SingleOrDefault(turn => turn.Status == TurnStatus.InProgress) ?? child._resumedTurn;
            if (active is not null)
            {
                child.ObserveTurnStarted(new() { ThreadId = binding.ThreadId, Turn = active });
                foreach (var item in active.Items)
                    if (!child.IsRecoveredChildItem(active.Id, ItemIdentity(item))) child.RegisterNativeTool(active.Id, item);
                child._resumedNativeCalls = child._nativeTools.Values.Where(tool => tool.CallId.StartsWith($"codex:{binding.ThreadId}:{active.Id}:", StringComparison.Ordinal)
                    && !child.IsRecoveredChildItem(active.Id, tool.Arguments.GetProperty("id").GetString())).ToArray();
            }
            view.Start();
            child._reader = child.PumpAsync(_client, child._messages, child._readerLifetime.Token, route.Input.Reader);
            child.StartBackgroundMonitor();
            route.Ready.TrySetResult(view);
            await child._reader.ConfigureAwait(false);
            if (!token.IsCancellationRequested) await DrainQuarantinedChildAsync(route, token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var failure = ex;
            if (!route.Ready.Task.IsCompletedSuccessfully && route.Engine is { } child)
            {
                try
                {
                    if (route.View is { } view) await view.ShutdownAsync().ConfigureAwait(false);
                    await child.DisposeAsync().ConfigureAwait(false);
                    route.View = null;
                    route.Engine = null;
                }
                catch (Exception cleanup)
                {
                    // Keep the child and its lease so the owner can retry shutdown.
                    failure = new AggregateException(ex, cleanup);
                }
            }
            if (route.Engine is null) route.Lease.Dispose();
            route.Ready.TrySetException(failure);
            // Unknown or quarantined traffic cannot borrow the root context. Keep draining and deny callbacks.
            try
            {
                // A journal-only resume can retire an unused owner as soon as Ready fails.
                if (_persistence is { } context && !token.IsCancellationRequested)
                    await context.Store.AppendEventsAsync(context.Provider.ProtocolFamily, context.Provider.ProviderKey, sessionId,
                        [new AgentRawEvent(context.ProviderId, sessionId, DateTimeOffset.UtcNow, "codex.childUnavailable", Schema("\"" + JsonEncodedText.Encode(route.ThreadId) + "\""))], token).ConfigureAwait(false);
                if (!token.IsCancellationRequested) await DrainQuarantinedChildAsync(route, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
    }

    private async Task VerifyAncestryAsync(NativeThread child, NativeThread root, CancellationToken token)
    {
        if (child.CanAcceptDirectInput != false || child.SessionId != root.SessionId || child.Id == root.Id)
            throw new IOException("The thread is not an owned native descendant.");
        var seen = new HashSet<string>(StringComparer.Ordinal) { child.Id };
        var current = child;
        while (current.ParentThreadId != root.Id)
        {
            if (current.ParentThreadId is null || !seen.Add(current.ParentThreadId) || seen.Count > 128)
                throw new IOException("Native child ancestry does not reach the original owner.");
            current = (await _client!.ThreadReadAsync(new() { ThreadId = current.ParentThreadId }, token).ConfigureAwait(false)).Thread;
            if (current.SessionId != root.SessionId || current.CanAcceptDirectInput != false) throw new IOException("Native ancestry crosses another session.");
        }
    }

    private async Task FindSpawnProofAsync(ChildRoute route, string parentId, CancellationToken token)
    {
        if (route.Spawn.Task.IsCompletedSuccessfully) return;
        foreach (var entry in await ReadItemsAsync(parentId, token).ConfigureAwait(false))
        {
            if (entry.Item is ThreadItem.SubAgentActivityThreadItem { Kind: SubAgentActivityKind.Started } spawn && spawn.AgentThreadId == route.ThreadId)
                route.Spawn.TrySetResult(new(parentId, entry.TurnId));
        }
    }

    private ValueTask SaveChildBindingAsync(AgentNativeSessionBinding child, CancellationToken token)
        => UpdateBindingAsync(binding => binding with { Children = [.. binding.Children.Where(item => item.ThreadId != child.ThreadId), child] }, _request, token);

    internal async Task<IAgentSession> ResumeChildAsync(AgentNativeSessionBinding binding, CancellationToken token)
    {
        if (binding.RootOwnerId != OwnerId || binding.RootSessionId != sessionId || binding.RootThreadId != _binding?.ThreadId || !_binding.Children.Contains(binding))
            throw new IOException("The native child does not belong to this immutable owner.");
        return await GetChildRoute(binding.ThreadId).Ready.Task.WaitAsync(token).ConfigureAwait(false);
    }

    private async Task RestoreChildrenAsync(CancellationToken token)
    {
        if (_root is not null || _binding is null || _persistence?.Options.NativeChildren is null) return;
        await _childRestoreGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var cursor = (string?)null;
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            do
            {
                var page = await _client!.ThreadListAsync(new() { AncestorThreadId = _binding.ThreadId, Cursor = cursor, Limit = 100 }, token).ConfigureAwait(false);
                foreach (var native in page.Data) GetChildRoute(native.Id);
                cursor = page.NextCursor;
                if (cursor is not null && !cursors.Add(cursor)) throw new IOException("Codex repeated a native descendant cursor.");
            } while (cursor is not null);
            foreach (var child in _binding.Children) GetChildRoute(child.ThreadId);
        }
        finally { _childRestoreGate.Release(); }
    }

    internal async Task RestorePassiveOwnerAsync(AgentProviderSessionContext context, CodexOwnerCheckpoint checkpoint, CancellationToken token)
    {
        using var operation = Leases.Acquire(CodexOwnerLeases.Kind.Operation);
        await _turnGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_client is not null) return;
            _persistence = context;
            _binding = checkpoint.Binding;
            _checkpointSequence = checkpoint.Sequence;
            _attachmentRetired = true;
            _client = await CodexConnectionFactory.ConnectAsync(options, checkpoint.WorkingDirectory, token, harness: true,
                environment: context.Options.Environment, allowChildren: context.Options.NativeChildren is not null).ConfigureAwait(false);
            _messages = ChannelForRecovery();
            StartBackgroundProjection();
            _readerLifetime = new();
            _reader = PumpAsync(_client, _messages, _readerLifetime.Token);
            var resumed = await _client.ThreadResumeAsync(new() { ThreadId = _binding.ThreadId, DeveloperInstructions = _binding.DeveloperInstructions, Cwd = checkpoint.WorkingDirectory }, token).ConfigureAwait(false);
            if (resumed.Thread.Id != _binding.ThreadId || resumed.Thread.CanAcceptDirectInput == false) throw new IOException("The original native root could not be resumed.");
            foreach (var command in _binding.RetainedCommands.Where(command => !command.FinalObserved))
            {
                var waiting = new NativeTool(command.CallId, "codex_native", ObjectSchema(), Interlocked.Increment(ref _nativeToolSequence))
                    { ProcessId = command.ProcessId, Deferred = true, Exposed = true, CommandLease = Leases.Acquire(CodexOwnerLeases.Kind.Background) };
                if (!_nativeTools.TryAdd(command.CallId, waiting)) waiting.CommandLease.Dispose();
            }
            StartBackgroundMonitor();
            await RestoreChildrenAsync(token).ConfigureAwait(false);
        }
        catch { await CloseConnectionAsync().ConfigureAwait(false); throw; }
        finally { _turnGate.Release(); }
    }

    private sealed record SpawnProof(string ParentThreadId, string TurnId);
    private sealed class ChildRoute(string id, CodexOwnerLeases.Lease lease)
    {
        internal string ThreadId { get; } = id;
        internal CodexOwnerLeases.Lease Lease { get; } = lease;
        internal Lock Gate { get; } = new();
        internal Channel<CodexServerMessage> Input { get; } = Channel.CreateBounded<CodexServerMessage>(1024);
        internal TaskCompletionSource<SpawnProof> Spawn { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<IAgentSession> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Verified { get; set; }
        internal CodexSession? Engine { get; set; }
        internal CodexNativeSessionView? View { get; set; }
        internal Task? Work { get; set; }
    }
}
