using System.Text.Json;
using System.Threading.Channels;
using CodeAlta.Agent.Runtime;
using CodeAlta.Codex;

namespace CodeAlta.Agent.Codex;

internal sealed partial class CodexSession
{
    private Channel<NativeTool>? _backgroundProjection;
    private Task? _backgroundProjector;

    private void StartBackgroundProjection()
    {
        if (_backgroundProjection is not null) return;
        // Each tool has at most one queued handle; output bursts are coalesced and explicitly truncated.
        _backgroundProjection = Channel.CreateUnbounded<NativeTool>(new() { SingleReader = true, SingleWriter = false });
        _backgroundProjector = ProjectBackgroundAsync(_backgroundProjection);
    }

    private void ObserveNativeOutput(NativeTool tool, string delta)
    {
        lock (tool.Gate)
        {
            if (!tool.Deferred)
            {
                if (!tool.Output.Writer.TryWrite(delta)) throw new IOException("Codex output buffer overflowed before the native tool yielded.");
                return;
            }
            var remaining = 131_072 - tool.LateOutput.Length;
            if (remaining > 0) tool.LateOutput.Append(delta.AsSpan(0, Math.Min(delta.Length, remaining)));
            if (delta.Length > remaining) tool.OutputTruncated = true;
            ScheduleBackgroundProjection(tool);
        }
    }

    // Called under the tool gate, without waiting for disk or a host consumer on the protocol reader.
    private void ScheduleBackgroundProjection(NativeTool tool)
    {
        if (tool.ProjectionQueued) return;
        tool.ProjectionLease = Leases.Acquire(CodexOwnerLeases.Kind.Operation);
        tool.ProjectionQueued = true;
        if (_backgroundProjection?.Writer.TryWrite(tool) != true)
        {
            tool.ProjectionQueued = false;
            tool.ProjectionLease.Dispose();
            tool.ProjectionLease = null;
            throw new IOException("The owned Codex background projector has closed.");
        }
    }

    private async Task ProjectBackgroundAsync(Channel<NativeTool> projections)
    {
        var streams = new Dictionary<string, AgentSecretTextStream>(StringComparer.Ordinal);
        await foreach (var tool in projections.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            string output;
            ThreadItem? final;
            CodexOwnerLeases.Lease? operation;
            lock (tool.Gate)
            {
                output = tool.LateOutput.ToString() + (tool.OutputTruncated ? "\n[CodeAlta truncated a burst of background output; the final native outcome retains its aggregated output.]" : "");
                tool.LateOutput.Clear();
                tool.OutputTruncated = false;
                final = tool.FinalProjected ? null : tool.FinalItem;
                operation = tool.ProjectionLease;
                tool.ProjectionLease = null;
                tool.ProjectionQueued = false;
            }
            try
            {
                if (_persistence is { } context)
                {
                    var events = new List<AgentEvent>();
                    if (context.SecretMasker is { IsEmpty: false } masker)
                    {
                        if (!streams.TryGetValue(tool.CallId, out var stream)) streams[tool.CallId] = stream = masker.CreateStream();
                        output = stream.Write(output);
                        if (final is not null)
                        {
                            output += stream.Flush();
                            streams.Remove(tool.CallId);
                        }
                    }
                    if (output.Length != 0) events.Add(new AgentContentDeltaEvent(context.ProviderId, sessionId, DateTimeOffset.UtcNow, tool.RunId,
                        AgentContentKind.CommandOutput, tool.CallId + ":background:output", tool.CallId, output));
                    if (final is not null)
                    {
                        var details = JsonSerializer.SerializeToElement(final, CodexProtocolJsonContext.Default.ThreadItem);
                        var result = NativeResult(final);
                        details = context.SecretMasker?.MaskElement(details) ?? details;
                        result = context.SecretMasker?.MaskResult(result) ?? result;
                        events.Add(new AgentRawEvent(context.ProviderId, sessionId, DateTimeOffset.UtcNow, "codex.backgroundOutcome", details, tool.RunId));
                        events.Add(new AgentContentCompletedEvent(context.ProviderId, sessionId, DateTimeOffset.UtcNow, tool.RunId,
                            AgentContentKind.ToolOutput, tool.CallId + ":background:completed", tool.CallId,
                            string.Join("\n", result.Items.OfType<AgentToolResultItem.Text>().Select(text => text.Value)), details));
                    }
                    if (events.Count != 0)
                    {
                        await context.Store.AppendEventsAsync(context.Provider.ProtocolFamily, context.Provider.ProviderKey, sessionId, events, CancellationToken.None).ConfigureAwait(false);
                        // Publication cannot write replacement provider state or mutate its conversation.
                        if (_root is not null && context.PublishEvents is { } childPublish) childPublish(events);
                        else if (!_attachmentRetired && _attachment?.Context?.PublishEvents is { } publish) publish(events);
                    }
                    if (final is not null)
                        await UpdateBindingAsync(binding => binding with { RetainedCommands = binding.RetainedCommands.Select(command => command.CallId == tool.CallId ? command with { FinalObserved = true } : command).ToArray() }, null, CancellationToken.None).ConfigureAwait(false);
                }
                if (final is not null)
                {
                    lock (tool.Gate) { tool.FinalProjected = true; tool.CommandLease?.Dispose(); tool.CommandLease = null; }
                }
            }
            catch (Exception ex)
            {
                _messages?.Writer.TryComplete(ex);
                if (_readerLifetime is { } lifetime) await lifetime.CancelAsync().ConfigureAwait(false);
            }
            finally { operation?.Dispose(); }
        }
    }

    private async Task<bool> ResolveTurnToolsAsync(TurnCompletedNotification terminal)
    {
        using var operation = Leases.Acquire(CodexOwnerLeases.Kind.Operation);
        var prefix = $"codex:{terminal.ThreadId}:{terminal.Turn.Id}:";
        var pending = _nativeTools.Values.Where(tool => tool.CallId.StartsWith(prefix, StringComparison.Ordinal) && !tool.Completion.Task.IsCompleted).ToArray();
        if (pending.Length == 0) return true;
        await RefreshBackgroundTasksAsync(_ownerLifetime.Token).ConfigureAwait(false);
        foreach (var tool in pending)
        {
            var background = BackgroundTasks.FirstOrDefault(task => task.ToolCallId == tool.CallId);
            if (tool.ProcessId is not null && background?.TaskId == $"codex:{terminal.ThreadId}:terminal:{tool.ProcessId}")
            {
                lock (tool.Gate) { if (tool.Completion.Task.IsCompleted) continue; tool.Deferred = true; }
                var itemId = tool.Arguments.GetProperty("id").GetString()!;
                await UpdateBindingAsync(binding => binding with { RetainedCommands = binding.RetainedCommands.Any(command => command.CallId == tool.CallId)
                    ? binding.RetainedCommands : [.. binding.RetainedCommands, new(tool.CallId, terminal.Turn.Id, itemId, tool.ProcessId)] }, _request, _ownerLifetime.Token).ConfigureAwait(false);
                lock (tool.Gate)
                {
                    tool.Completion.TrySetResult(tool.FinalItem is { } final ? NativeResult(final) : new(true,
                        [new AgentToolResultItem.Text($"Codex command is still running in background process {tool.ProcessId}; its final outcome will be recorded separately.")]));
                    tool.Output.Writer.TryComplete();
                }
                continue;
            }
            lock (tool.Gate)
            {
                if (tool.Completion.Task.IsCompleted) continue;
                if (tool.ProcessId is null)
                {
                    var failure = new IOException("Codex ended the turn without an observed tool outcome.");
                    tool.Completion.TrySetException(failure);
                    tool.Output.Writer.TryComplete(failure);
                    continue;
                }
            }
            // An exited PTY can disappear from the live list before its final item is delivered.
            try { await tool.Completion.Task.WaitAsync(options.ControlTimeout, _ownerLifetime.Token).ConfigureAwait(false); }
            catch (TimeoutException)
            {
                lock (tool.Gate)
                {
                    tool.Deferred = true;
                    var failure = new IOException("The native command outcome remains uncertain; its process ownership is retained.");
                    tool.Completion.TrySetException(failure);
                    tool.Output.Writer.TryComplete(failure);
                }
            }
        }
        return true;
    }
}
