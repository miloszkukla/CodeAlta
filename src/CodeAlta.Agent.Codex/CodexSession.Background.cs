using CodeAlta.Codex;

namespace CodeAlta.Agent.Codex;

internal sealed partial class CodexSession
{
    private readonly SemaphoreSlim _backgroundQueryGate = new(1, 1);
    private readonly Lock _backgroundGate = new();
    private readonly Dictionary<string, CodexOwnerLeases.Lease> _backgroundLeases = new(StringComparer.Ordinal);
    private IReadOnlyList<AgentBackgroundTask> _backgroundTasks = [];
    private readonly HashSet<string> _stoppedBackground = new(StringComparer.Ordinal);
    private Action<IReadOnlyList<AgentBackgroundTask>, IReadOnlyList<AgentBackgroundTaskEnd>>? _onBackgroundTasks;
    private CancellationTokenSource? _backgroundLifetime;
    private Task? _backgroundMonitor;
    internal Func<CodexSession, ValueTask>? Retire { get; set; }
    private Task? _retirement;

    internal IReadOnlyList<AgentBackgroundTask> BackgroundTasks { get { lock (_backgroundGate) return _backgroundTasks; } }

    internal IDisposable OnBackgroundTasksChanged(Action<IReadOnlyList<AgentBackgroundTask>, IReadOnlyList<AgentBackgroundTaskEnd>> handler)
    {
        lock (_backgroundGate) _onBackgroundTasks = handler;
        return new Registration(() => { lock (_backgroundGate) { if (_onBackgroundTasks == handler) _onBackgroundTasks = null; } });
    }

    private void StartBackgroundMonitor()
    {
        if (_backgroundMonitor is not null) return;
        _backgroundLifetime = new();
        _backgroundMonitor = MonitorBackgroundAsync(_backgroundLifetime.Token);
    }

    private async Task MonitorBackgroundAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                try { await RefreshBackgroundTasksAsync(token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is TimeoutException or CodexRpcException)
                {
                    // A failed read preserves the last observed tasks and their ownership.
                    await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
                    continue;
                }
                if (_attachmentRetired && _attachment is null && !Leases.HasRetainedWork && Retire is { } retire)
                {
                    // Retirement must not await the monitor from inside that same monitor.
                    if (_retirement is null || _retirement.IsCompletedSuccessfully)
                        _retirement = Task.Run(async () => await retire(this).ConfigureAwait(false));
                }
                await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException) { }
    }

    private async Task RefreshBackgroundTasksAsync(CancellationToken token)
    {
        using var operation = Leases.Acquire(CodexOwnerLeases.Kind.Operation);
        await _backgroundQueryGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_client is not { } client || _binding is not { } binding) return;
            var terminals = new List<ThreadBackgroundTerminal>();
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            string? cursor = null;
            do
            {
                var page = await client.ThreadBackgroundTerminalsListAsync(new() { ThreadId = binding.ThreadId, Cursor = cursor, Limit = 100 }, token).ConfigureAwait(false);
                terminals.AddRange(page.Data);
                cursor = page.NextCursor;
                if (cursor is not null && !cursors.Add(cursor)) throw new IOException("Codex repeated a background terminal cursor.");
            } while (cursor is not null);
            if (terminals.Count != 0) client.CaptureOwnedDescendants();
            Action<IReadOnlyList<AgentBackgroundTask>, IReadOnlyList<AgentBackgroundTaskEnd>>? notify;
            AgentBackgroundTask[] tasks;
            AgentBackgroundTaskEnd[] ended;
            lock (_backgroundGate)
            {
                var ids = terminals.Select(terminal => $"codex:{binding.ThreadId}:terminal:{terminal.ProcessId}").ToHashSet(StringComparer.Ordinal);
                var finishing = _backgroundTasks.Where(task => !ids.Contains(task.TaskId) && AwaitingBackgroundOutcome(task)).ToArray();
                foreach (var task in finishing) ids.Add(task.TaskId);
                ended = _backgroundTasks.Where(task => !ids.Contains(task.TaskId))
                    .Select(BackgroundOutcome).ToArray();
                tasks = terminals.Select(terminal =>
                {
                    var id = $"codex:{binding.ThreadId}:terminal:{terminal.ProcessId}";
                    if (!_backgroundLeases.ContainsKey(id)) _backgroundLeases.Add(id, Leases.Acquire(CodexOwnerLeases.Kind.Background));
                    var origin = _backgroundTasks.FirstOrDefault(task => task.TaskId == id)?.ToolCallId ?? _nativeTools.Values
                        .Where(tool => tool.CallId.EndsWith(":" + terminal.ItemId, StringComparison.Ordinal)).OrderByDescending(tool => tool.Sequence).FirstOrDefault()?.CallId;
                    return new AgentBackgroundTask(id, "command", terminal.Command, origin, null,
                        _backgroundTasks.FirstOrDefault(task => task.TaskId == id)?.StartedAt ?? DateTimeOffset.UtcNow);
                }).Concat(finishing).ToArray();
                foreach (var end in ended) { _backgroundLeases[end.TaskId].Dispose(); _backgroundLeases.Remove(end.TaskId); }
                notify = tasks.Select(task => task.TaskId).SequenceEqual(_backgroundTasks.Select(task => task.TaskId)) ? null : _onBackgroundTasks;
                _backgroundTasks = Array.AsReadOnly(tasks);
            }
            notify?.Invoke(Array.AsReadOnly(tasks), Array.AsReadOnly(ended));
        }
        finally { _backgroundQueryGate.Release(); }
    }

    private bool AwaitingBackgroundOutcome(AgentBackgroundTask task)
    {
        if (task.ToolCallId is null || !_nativeTools.TryGetValue(task.ToolCallId, out var tool) || tool.ProcessId is null) return false;
        lock (tool.Gate) return tool.FinalItem is null || tool.Deferred && !tool.FinalProjected;
    }

    private AgentBackgroundTaskEnd BackgroundOutcome(AgentBackgroundTask task)
    {
        var outcome = _stoppedBackground.Remove(task.TaskId) ? AgentBackgroundTaskOutcome.Stopped : AgentBackgroundTaskOutcome.Completed;
        string? summary = null;
        if (task.ToolCallId is { } call && _nativeTools.TryGetValue(call, out var tool))
        {
            lock (tool.Gate)
            {
                if (tool.FinalItem is { } item)
                {
                    var result = NativeResult(item);
                    if (outcome != AgentBackgroundTaskOutcome.Stopped && !result.Success) outcome = AgentBackgroundTaskOutcome.Failed;
                    summary = result.Error;
                }
            }
        }
        return new(task.TaskId, task.ToolCallId, outcome, summary);
    }

    private async Task StopOwnedTerminalsOnShutdownAsync()
    {
        if (_root is not null || _client is not { } client || _binding is not { } binding) return;
        using var deadline = new CancellationTokenSource(options.ControlTimeout);
        var token = deadline.Token;
        try
        {
            // Native termination can remove wrappers and reparent their children before CLI disposal.
            client.CaptureOwnedDescendants();
            await _backgroundQueryGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var root = (await client.ThreadReadAsync(new() { ThreadId = binding.ThreadId }, token).ConfigureAwait(false)).Thread;
                if (root.Id != binding.ThreadId || root.CanAcceptDirectInput == false) throw new IOException("The shutdown root no longer matches its native owner.");
                var threads = new Dictionary<string, CodeAlta.CodexAppServer.Protocol.Thread>(StringComparer.Ordinal) { [root.Id] = root };
                string? cursor = null;
                var cursors = new HashSet<string>(StringComparer.Ordinal);
                do
                {
                    var page = await client.ThreadListAsync(new() { AncestorThreadId = root.Id, Cursor = cursor, Limit = 100 }, token).ConfigureAwait(false);
                    foreach (var child in page.Data)
                    {
                        if (child.CanAcceptDirectInput != false || child.SessionId != root.SessionId) continue;
                        await VerifyAncestryAsync(child, root, token).ConfigureAwait(false);
                        threads[child.Id] = child;
                        if (threads.Count > 129) throw new IOException("Too many owned native descendants during shutdown.");
                    }
                    cursor = page.NextCursor;
                    if (cursor is not null && !cursors.Add(cursor)) throw new IOException("Codex repeated a shutdown descendant cursor.");
                } while (cursor is not null);
                foreach (var id in binding.Children.Select(child => child.ThreadId).Concat(_children.Values.Where(route => route.Verified).Select(route => route.ThreadId)).Distinct(StringComparer.Ordinal))
                {
                    if (threads.ContainsKey(id)) continue;
                    var child = (await client.ThreadReadAsync(new() { ThreadId = id }, token).ConfigureAwait(false)).Thread;
                    if (child.Id != id) throw new IOException("Codex read another native shutdown descendant.");
                    await VerifyAncestryAsync(child, root, token).ConfigureAwait(false);
                    threads.Add(id, child);
                }
                foreach (var thread in threads.Values)
                {
                    if (thread.Status is ThreadStatus.NotLoadedThreadStatus) continue;
                    while (true)
                    {
                        var processes = new HashSet<string>(StringComparer.Ordinal);
                        cursor = null;
                        cursors.Clear();
                        do
                        {
                            var page = await client.ThreadBackgroundTerminalsListAsync(new() { ThreadId = thread.Id, Cursor = cursor, Limit = 100 }, token).ConfigureAwait(false);
                            foreach (var terminal in page.Data) processes.Add(terminal.ProcessId);
                            cursor = page.NextCursor;
                            if (cursor is not null && !cursors.Add(cursor)) throw new IOException("Codex repeated a shutdown terminal cursor.");
                        } while (cursor is not null);
                        if (processes.Count == 0) break;
                        foreach (var process in processes)
                        {
                            client.CaptureOwnedDescendants();
                            await client.ThreadBackgroundTerminalsTerminateAsync(new() { ThreadId = thread.Id, ProcessId = process }, token).ConfigureAwait(false);
                        }
                        // A false termination response can race a normal exit; the fresh list is authoritative.
                        await Task.Delay(25, token).ConfigureAwait(false);
                    }
                }
            }
            finally { _backgroundQueryGate.Release(); }
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested)
        {
            throw new AgentDependencyRetentionException(sessionId, "native terminal shutdown", [new TimeoutException("Owned native terminal cleanup exceeded its deadline.", ex)], this);
        }
        catch (Exception ex) { throw new AgentDependencyRetentionException(sessionId, "native terminal shutdown", [ex], this); }
    }

    internal async Task<bool> StopBackgroundTaskAsync(string taskId, CancellationToken token)
    {
        using var operation = Leases.Acquire(CodexOwnerLeases.Kind.Operation);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _ownerLifetime.Token);
        token = lifetime.Token;
        await RefreshBackgroundTasksAsync(token).ConfigureAwait(false);
        if (_binding is not { } binding || _client is not { } client || !BackgroundTasks.Any(task => task.TaskId == taskId)) return false;
        var prefix = $"codex:{binding.ThreadId}:terminal:";
        if (!taskId.StartsWith(prefix, StringComparison.Ordinal)) return false;
        bool terminated;
        await _backgroundQueryGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!BackgroundTasks.Any(task => task.TaskId == taskId)) return false;
            client.CaptureOwnedDescendants();
            var response = await client.ThreadBackgroundTerminalsTerminateAsync(new() { ThreadId = binding.ThreadId, ProcessId = taskId[prefix.Length..] }, token).ConfigureAwait(false);
            terminated = response.Terminated;
            if (terminated) { lock (_backgroundGate) _stoppedBackground.Add(taskId); }
        }
        finally { _backgroundQueryGate.Release(); }
        await RefreshBackgroundTasksAsync(token).ConfigureAwait(false);
        return terminated;
    }
}
