using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Agent.Runtime;
using CodeAlta.Codex;

namespace CodeAlta.Agent.Codex;

internal sealed partial class CodexSession
{
    internal sealed class ChildHistoryMismatchException() : IOException("The child history no longer matches its native thread.");

    private static bool MatchesHistory(CodexBinding binding, IReadOnlyList<AgentConversationMessage> conversation,
        AgentProviderSessionContext? journal = null)
    {
        if (binding.HistoryMessages < 0 || binding.HistoryMessages > conversation.Count) return false;
        var prefix = conversation.Take(binding.HistoryMessages);
        if (HistoryHash(prefix) == binding.HistoryHash) return true;
        // Rebuild historical attachments from the recorded inputs. Never strip a caption
        // from the conversation by its text, since a user may have written the same words.
        if (journal is not null)
        {
            var original = AgentSession.ReplayConversation(journal.History, journal.State, normalizeMissingResults: false, originalAttachments: true);
            if (binding.HistoryMessages > original.Count) return false;
            prefix = original.Take(binding.HistoryMessages);
        }
        else if (!prefix.Any(static message => message.Parts.Any(IsObservedResult))) return false;
        return Hash(string.Join("\n", prefix.Select(SerializeOriginalMessage))) == binding.HistoryHash;
    }

    private static bool IsObservedResult(AgentMessagePart part)
        => part is AgentMessagePart.ToolResult { Result.Origin: AgentToolResultOrigin.Observed };

    // Original Codex journals hashed observed tool outcomes with the default origin
    // written explicitly. Restore just that field, then verify the entire prefix.
    // The next successful checkpoint uses the current serialization.
    private static string SerializeOriginalMessage(AgentConversationMessage message)
    {
        if (!message.Parts.Any(IsObservedResult))
            return JsonSerializer.Serialize(message, AgentJsonSerializerContext.Default.AgentConversationMessage);
        var original = JsonSerializer.SerializeToNode(message, AgentJsonSerializerContext.Default.AgentConversationMessage)!;
        for (var index = 0; index < message.Parts.Count; index++)
            if (IsObservedResult(message.Parts[index]))
                original["parts"]![index]!["result"]!["origin"] = nameof(AgentToolResultOrigin.Observed);
        return original.ToJsonString();
    }

    internal async Task<AgentProviderRecoveryResult> RecoverAsync(AgentProviderSessionContext context, CodexBinding binding, CancellationToken token)
    {
        using var operation = Leases.Acquire(CodexOwnerLeases.Kind.Operation);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _ownerLifetime.Token);
        token = lifetime.Token;
        await _turnGate.WaitAsync(token).ConfigureAwait(false);
        var keepRetainedOwner = false;
        try
        {
            if (!CodexOwnerCheckpoint.TryReadLatest(context.History, OwnerId, _root?.SessionId ?? sessionId, context.Provider.ProviderKey,
                options, child: _root is not null, out var checkpoint))
                throw new IOException("The durable Codex owner does not match this session or profile.");
            if (checkpoint is not null && checkpoint.Sequence > _checkpointSequence) binding = checkpoint.Binding;
            var canonical = AgentSession.ReplayConversation(context.History, context.State, normalizeMissingResults: false);
            if (!MatchesHistory(binding, canonical, context))
            {
                // A native child cannot start a replacement thread of its own.
                if (_root is not null) throw new ChildHistoryMismatchException();
                if (Leases.HasRetainedWork)
                {
                    // This refuses a new attachment. The original owner still serves its children and terminals.
                    keepRetainedOwner = true;
                    throw new InvalidOperationException("Codex history replacement remains pending while native work retains its original binding.");
                }
                await CloseConnectionAsync().ConfigureAwait(false);
                var replaced = context.State with { ProviderSessionId = null, ProviderState = null };
                await context.Store.UpsertStateAsync(replaced, token).ConfigureAwait(false);
                return new(replaced, context.History);
            }
            _persistence = context;
            _binding = binding;
            _checkpointSequence = Math.Max(_checkpointSequence, checkpoint?.Sequence ?? 0);
            if (_client is null)
            {
                _client = await CodexConnectionFactory.ConnectAsync(options, context.Summary.ExecutionDirectory, token, harness: true,
                environment: context.Options.Environment, allowChildren: context.Options.NativeChildren is not null).ConfigureAwait(false);
                _messages = ChannelForRecovery();
                StartBackgroundProjection();
                _readerLifetime = new();
                _reader = PumpAsync(_client, _messages, _readerLifetime.Token);
                var resumed = await _client.ThreadResumeAsync(new() { ThreadId = binding.ThreadId, DeveloperInstructions = binding.DeveloperInstructions,
                    Cwd = context.Summary.ExecutionDirectory }, token).ConfigureAwait(false);
                if (resumed.Thread.Id != binding.ThreadId || _root is null && resumed.Thread.CanAcceptDirectInput == false)
                    throw new IOException("The durable Codex binding is not an owned root thread.");
            }
            var turns = await ReadTurnsAsync(binding.ThreadId, token).ConfigureAwait(false);
            if (_root is not null) _resumedTurn = turns.SingleOrDefault(turn => turn.Status == TurnStatus.InProgress);
            var items = await ReadItemsAsync(binding.ThreadId, token, turns).ConfigureAwait(false);
            if (_root is not null)
                lock (_noticeGate)
                {
                    foreach (var turn in turns.Where(turn => turn.Status != TurnStatus.InProgress)) _recoveredChildTurns.Add(turn.Id);
                    foreach (var item in items.Where(item => item.CompletedAtMs is not null))
                        if (ItemIdentity(item.Item) is { } id) _recoveredChildItems.Add(item.TurnId + ":" + id);
                }
            var history = context.History.ToList();
            var additions = new List<AgentEvent>();
            var ids = history.OfType<AgentContentCompletedEvent>().Select(item => item.ContentId).ToHashSet(StringComparer.Ordinal);
            var nativeUsers = items.Select(item => item.Item).OfType<ThreadItem.UserMessageThreadItem>().ToArray();
            string? blocked = null;
            if (binding.InputPending)
            {
                var matches = nativeUsers.Where(item => item.ClientId == binding.InputAttemptId).ToArray();
                if (matches.Length == 1)
                    binding = binding with { InputPending = false, Users = Math.Max(binding.Users, binding.InputTargetUsers ?? (binding.TurnId is null ? binding.Users + binding.PendingUsers : binding.Users)), PendingUsers = 0, InputTargetUsers = null, BootstrapAcknowledged = true };
                else blocked = "Codex input acceptance is uncertain. No input was resent; inspect the native transcript before replacing this binding.";
            }
            foreach (var attempt in binding.AcceptedInputs)
            {
                var accepted = attempt.Accepted || nativeUsers.Count(item => item.ClientId == attempt.ClientMessageId) == 1;
                if (!accepted) { blocked = "Codex steering acceptance is uncertain. The input will not be resent automatically."; continue; }
                var alreadyJournaled = history.OfType<AgentRawEvent>().Concat(additions.OfType<AgentRawEvent>()).Any(raw => raw.BackendEventType == "local.userMessage" &&
                    raw.Raw.TryGetProperty("nativeClientMessageId", out var id) && id.GetString() == attempt.ClientMessageId);
                if (!alreadyJournaled)
                {
                    var rawInput = JsonNode.Parse(JsonSerializer.Serialize(attempt.Input, AgentJsonSerializerContext.Default.AgentInput))!.AsObject();
                    rawInput["nativeClientMessageId"] = attempt.ClientMessageId;
                    additions.Add(new AgentRawEvent(context.ProviderId, sessionId, DateTimeOffset.UtcNow, "local.userMessage", Schema(rawInput.ToJsonString())));
                    var message = new AgentConversationMessage(AgentConversationRole.User, AgentSession.MapInputItems(attempt.Input.Items));
                    canonical.Add(message);
                    additions.Add(new AgentContentCompletedEvent(context.ProviderId, sessionId, DateTimeOffset.UtcNow, null, AgentContentKind.User,
                        $"native:user:{attempt.ClientMessageId}", null, string.Join("\n", message.Parts.OfType<AgentMessagePart.Text>().Select(text => text.Value))));
                }
                binding = binding with { AcceptedInputs = binding.AcceptedInputs.Select(item => item.ClientMessageId == attempt.ClientMessageId ? item with { Accepted = true, Journaled = true } : item).ToArray(),
                    Users = binding.Users + (attempt.Accepted ? 0 : 1) };
            }
            foreach (var invocation in binding.Invocations.ToArray())
            {
                var record = invocation;
                var observed = canonical.SelectMany(message => message.Parts).OfType<AgentMessagePart.ToolResult>()
                    .LastOrDefault(result => result.CallId == record.CallId && result.Result.Origin == AgentToolResultOrigin.Observed)?.Result;
                if (record.Result is null && observed is not null)
                    record = record with { Result = observed, Reply = await ToNativeResultAsync(observed, token).ConfigureAwait(false) };
                var prefix = $"codex:{record.ThreadId}:{record.TurnId}:";
                if (!record.CallId.StartsWith(prefix, StringComparison.Ordinal)) throw new IOException("The durable invocation identity is invalid.");
                var nativeId = record.CallId[prefix.Length..];
                var completed = record.NativeCompleted || record.RecoveryDelivered || items.Where(item => item.TurnId == record.TurnId).Select(item => item.Item).OfType<ThreadItem.DynamicToolCallThreadItem>()
                    .Any(item => item.Id == nativeId && item.Namespace == "codealta" && item.Tool == NativeFunction(record) && item.Status == DynamicToolCallStatus.Completed && record.Reply is { } reply && item.Success == reply.Success &&
                        item.ContentItems is { } content && content.SequenceEqual(reply.ContentItems));
                if (record.RecoveryItemId is { } recoveryId && record.RecoveryOutput is { } output)
                    completed |= items.Select(item => item.Item).OfType<ThreadItem.FunctionCallOutputThreadItem>().Count(item => item.Id == recoveryId && item.Name == NativeFunction(record) && item.Namespace == "codealta" && JsonElement.DeepEquals(JsonSerializer.SerializeToElement(item.Output, CodexProtocolJsonContext.Default.FunctionCallOutputBody), output)) == 1;
                if (completed) record = record with { NativeCompleted = true, RecoveryDelivered = record.RecoveryAttempted };
                if (record.Result is null)
                {
                    blocked = "A CodeAlta bridge action has an uncertain outcome. Recovery did not execute it again.";
                    AppendRecoveredMessage(new(AgentConversationRole.Tool, [new AgentMessagePart.ToolResult(record.CallId,
                        new(false, [new AgentToolResultItem.Text(blocked)], blocked) { Origin = AgentToolResultOrigin.SyntheticRecovery })]), record.CallId + ":uncertain", AgentContentKind.ToolOutput, blocked);
                }
                else
                {
                    if (observed is null) AppendRecoveredMessage(new(AgentConversationRole.Tool, [new AgentMessagePart.ToolResult(record.CallId, record.Result)]), record.CallId + ":result", AgentContentKind.ToolOutput, record.Result.Error ?? "Recovered observed CodeAlta result.");
                    if (!completed)
                    {
                        if (record.RecoveryAttempted || record.ReplyWritten)
                            blocked = "Delivery of an observed CodeAlta result is uncertain. Recovery did not deliver it again.";
                        else
                        {
                            if (additions.Count != 0)
                            {
                                await context.Store.AppendEventsAsync(context.Provider.ProtocolFamily, context.Provider.ProviderKey, sessionId, additions, token).ConfigureAwait(false);
                                history.AddRange(additions);
                                additions.Clear();
                            }
                            var body = RecoveryOutput(record.Reply!);
                            record = record with { RecoveryItemId = "codealta-recovery-" + Guid.CreateVersion7(), RecoveryOutput = body, RecoveryAttempted = true };
                            binding = ReplaceInvocation(binding, record);
                            _binding = binding;
                            await UpdateBindingAsync(static value => value, null, token).ConfigureAwait(false);
                            await _client.ThreadInjectItemsAsync(new() { ThreadId = binding.ThreadId,
                                Items = [JsonSerializer.SerializeToElement(new JsonObject
                                    {
                                        ["type"] = "function_call_output", ["id"] = record.RecoveryItemId, ["call_id"] = nativeId,
                                        ["name"] = NativeFunction(record), ["namespace"] = "codealta", ["output"] = JsonNode.Parse(body.GetRawText()),
                                    }, CodexRuntimeJsonContext.Default.JsonObject)] }, token).ConfigureAwait(false);
                            record = record with { RecoveryDelivered = true };
                        }
                    }
                }
                binding = ReplaceInvocation(binding, record);
            }
            foreach (var entry in items)
            {
                var id = ItemIdentity(entry.Item);
                if (id is null) continue;
                var contentId = $"codex:{binding.ThreadId}:{entry.TurnId}:{id}";
                if (entry.Item is ThreadItem.CommandExecutionThreadItem command && binding.RetainedCommands.FirstOrDefault(retained => retained.CallId == contentId) is { } retainedCommand)
                {
                    if (entry.CompletedAtMs is not null)
                    {
                        if (ids.Add(contentId + ":background:completed"))
                        {
                            var details = JsonSerializer.SerializeToElement(entry.Item, CodexProtocolJsonContext.Default.ThreadItem);
                            details = context.SecretMasker?.MaskElement(details) ?? details;
                            additions.Add(new AgentRawEvent(context.ProviderId, sessionId, DateTimeOffset.UtcNow, "codex.backgroundOutcome", details));
                            additions.Add(new AgentContentCompletedEvent(context.ProviderId, sessionId, DateTimeOffset.UtcNow, null, AgentContentKind.ToolOutput,
                                contentId + ":background:completed", contentId, context.SecretMasker?.MaskText(command.AggregatedOutput) ?? command.AggregatedOutput ?? "", details));
                        }
                        binding = binding with { RetainedCommands = binding.RetainedCommands.Select(retained => retained.CallId == contentId ? retained with { FinalObserved = true } : retained).ToArray() };
                    }
                    else if (!retainedCommand.FinalObserved)
                    {
                        RegisterNativeTool(entry.TurnId, command with { ProcessId = retainedCommand.ProcessId });
                        var waiting = _nativeTools[contentId];
                        lock (waiting.Gate) { waiting.Deferred = true; waiting.Exposed = true; }
                        blocked = "A retained native command has no observed final outcome. Its effect will not be repeated automatically.";
                    }
                }
                switch (entry.Item)
                {
                    case ThreadItem.AgentMessageThreadItem text when !ids.Contains(contentId):
                        AppendRecoveredMessage(new(AgentConversationRole.Assistant, [new AgentMessagePart.Text(text.Text)]), contentId, AgentContentKind.Assistant, text.Text); break;
                    case ThreadItem.ReasoningThreadItem reasoning when !ids.Contains(contentId):
                        AppendRecoveredMessage(new(AgentConversationRole.Assistant, [new AgentMessagePart.Reasoning(string.Join("\n", reasoning.Content ?? []), SummaryParts: reasoning.Summary)]), contentId, AgentContentKind.Reasoning, string.Join("\n", reasoning.Content ?? [])); break;
                    default:
                        if (NativeItemId(entry.Item) is not { } toolId) break;
                        var callId = $"codex:{binding.ThreadId}:{entry.TurnId}:{toolId}";
                        if (!canonical.SelectMany(message => message.Parts).OfType<AgentMessagePart.ToolCall>().Any(call => call.CallId == callId))
                            AppendRecoveredMessage(new(AgentConversationRole.Assistant, [new AgentMessagePart.ToolCall(callId, "codex_native", JsonSerializer.SerializeToElement(entry.Item, CodexProtocolJsonContext.Default.ThreadItem))]), contentId, AgentContentKind.Assistant, "Recovered native tool.");
                        if (entry.CompletedAtMs is null) break;
                        if (!canonical.SelectMany(message => message.Parts).OfType<AgentMessagePart.ToolResult>().Any(result => result.CallId == callId && result.Result.Origin == AgentToolResultOrigin.Observed))
                            AppendRecoveredMessage(new(AgentConversationRole.Tool, [new AgentMessagePart.ToolResult(callId, NativeResult(entry.Item))]), callId + ":result", AgentContentKind.ToolOutput, "Recovered observed native outcome.");
                        break;
                }
            }
            var observedNativeResults = canonical.SelectMany(message => message.Parts).OfType<AgentMessagePart.ToolResult>()
                .Where(result => result.Result.Origin == AgentToolResultOrigin.Observed).Select(result => result.CallId).ToHashSet(StringComparer.Ordinal);
            foreach (var call in canonical.SelectMany(message => message.Parts).OfType<AgentMessagePart.ToolCall>().ToArray())
            {
                if (call.Name != "codex_native" || !call.CallId.StartsWith($"codex:{binding.ThreadId}:", StringComparison.Ordinal) || observedNativeResults.Contains(call.CallId)) continue;
                if (_resumedTurn is { } active && call.CallId.StartsWith($"codex:{binding.ThreadId}:{active.Id}:", StringComparison.Ordinal)) continue;
                blocked = "A native action has an uncertain outcome. Recovery did not repeat its effect; inspect its native transcript before continuing.";
                AppendRecoveredMessage(new(AgentConversationRole.Tool, [new AgentMessagePart.ToolResult(call.CallId,
                    new(false, [new AgentToolResultItem.Text(blocked)], blocked) { Origin = AgentToolResultOrigin.SyntheticRecovery })]), call.CallId + ":uncertain", AgentContentKind.ToolOutput, blocked);
            }
            if (binding.RetainedCommands.Any(command => !command.FinalObserved && !items.Any(entry => entry.TurnId == command.TurnId && ItemIdentity(entry.Item) == command.ItemId)))
                blocked = "A retained native command is missing from native history. Its outcome is uncertain and its effect will not be repeated automatically.";
            if (binding.CompactionPending)
            {
                var success = turns.Any(turn => turn.Id == binding.TurnId && turn.Status == TurnStatus.Completed) && items.Any(item => item.TurnId == binding.TurnId && item.Item is ThreadItem.ContextCompactionThreadItem && item.CompletedAtMs is not null);
                if (success) binding = binding with { CompactionPending = false };
                else blocked = "Native compaction completion is uncertain. It was not repeated.";
            }
            if (blocked is not null && !history.OfType<AgentRawEvent>().Any(raw => raw.BackendEventType == "codex.recoveryWarning" && raw.Raw.ValueKind == JsonValueKind.String && raw.Raw.GetString() == blocked))
            {
                additions.Add(new AgentRawEvent(context.ProviderId, sessionId, DateTimeOffset.UtcNow, "codex.recoveryWarning", Schema("\"" + JsonEncodedText.Encode(blocked) + "\"")));
                additions.Add(new AgentContentCompletedEvent(context.ProviderId, sessionId, DateTimeOffset.UtcNow, null, AgentContentKind.Assistant, $"codex:recovery:{Guid.CreateVersion7()}", null, blocked));
            }
            if (additions.Count != 0)
            {
                await context.Store.AppendEventsAsync(context.Provider.ProtocolFamily, context.Provider.ProviderKey, sessionId, additions, token).ConfigureAwait(false);
                history.AddRange(additions);
            }
            binding = binding with { RecoveryBlockedReason = blocked, TurnId = null, HistoryMessages = canonical.Count, HistoryHash = HistoryHash(canonical) };
            _binding = binding;
            await UpdateBindingAsync(static value => value, null, token).ConfigureAwait(false);
            var state = context.State with { ProviderSessionId = binding.ThreadId, ProviderState = JsonSerializer.SerializeToElement(binding, CodexRuntimeJsonContext.Default.CodexBinding) };
            await context.Store.UpsertStateAsync(state, token).ConfigureAwait(false);
            await RefreshBackgroundTasksAsync(token).ConfigureAwait(false);
            StartBackgroundMonitor();
            await RestoreChildrenAsync(token).ConfigureAwait(false);
            return new(state, history);

            void AppendRecoveredMessage(AgentConversationMessage message, string contentId, AgentContentKind kind, string text)
            {
                if (message.Parts is [AgentMessagePart.ToolResult result] && canonical.SelectMany(item => item.Parts).OfType<AgentMessagePart.ToolResult>()
                    .Any(existing => existing.CallId == result.CallId && existing.Result.Origin == result.Result.Origin)) return;
                message = JournalMessage(message, context.SecretMasker);
                text = context.SecretMasker?.MaskText(text) ?? text;
                var serialized = JsonSerializer.SerializeToElement(message, AgentJsonSerializerContext.Default.AgentConversationMessage);
                additions.Add(new AgentRawEvent(context.ProviderId, sessionId, DateTimeOffset.UtcNow, message.Role == AgentConversationRole.Tool ? "local.toolMessage" : "local.assistantMessage", serialized));
                if (ids.Add(contentId)) additions.Add(new AgentContentCompletedEvent(context.ProviderId, sessionId, DateTimeOffset.UtcNow, null, kind, contentId, null, text));
                canonical.Add(message);
            }
        }
        catch when (!keepRetainedOwner) { await CloseConnectionAsync().ConfigureAwait(false); throw; }
        finally { _turnGate.Release(); }
    }

    private static System.Threading.Channels.Channel<CodexServerMessage> ChannelForRecovery()
        => System.Threading.Channels.Channel.CreateBounded<CodexServerMessage>(new System.Threading.Channels.BoundedChannelOptions(1024) { SingleReader = true, SingleWriter = true, FullMode = System.Threading.Channels.BoundedChannelFullMode.Wait });
    private static string NativeFunction(CodexInvocation record) => record.NativeFunction ?? (record.Name == "alta" ? "alta" : record.Name == "codealta_list_tools" ? "list_tools" : "call_tool");
    private static CodexBinding ReplaceInvocation(CodexBinding binding, CodexInvocation record)
        => binding with { Invocations = binding.Invocations.Select(item => item.CallId == record.CallId ? record : item).ToArray() };
    private static string? ItemIdentity(ThreadItem item) => item switch
    {
        ThreadItem.AgentMessageThreadItem text => text.Id, ThreadItem.ReasoningThreadItem reasoning => reasoning.Id,
        _ => NativeItemId(item),
    };
    private static JsonElement RecoveryOutput(DynamicToolCallContentItems reply)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartArray();
            foreach (var item in reply.ContentItems)
            {
                writer.WriteStartObject();
                if (item is DynamicToolCallOutputContentItem.InputTextDynamicToolCallOutputContentItem text) { writer.WriteString("type", "input_text"); writer.WriteString("text", text.Text); }
                else if (item is DynamicToolCallOutputContentItem.InputImageDynamicToolCallOutputContentItem image) { writer.WriteString("type", "input_image"); writer.WriteString("image_url", image.ImageUrl); }
                else throw new IOException("Unsupported observed result content.");
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
        using var document = JsonDocument.Parse(stream.ToArray());
        return document.RootElement.Clone();
    }
    private async Task<List<Turn>> ReadTurnsAsync(string threadId, CancellationToken token)
    {
        var result = new List<Turn>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            var page = await _client!.ThreadTurnsListAsync(new() { ThreadId = threadId, Cursor = cursor, Limit = 100, SortDirection = SortDirection.Asc, ItemsView = TurnItemsView.Full }, token).ConfigureAwait(false);
            result.AddRange(page.Data.Select(static turn => new Turn
            {
                Id = turn.Id, Status = turn.Status, Items = turn.Items, ItemsView = turn.ItemsView, Error = turn.Error,
                StartedAt = turn.StartedAt, CompletedAt = turn.CompletedAt, DurationMs = turn.DurationMs,
                ClientTurnId = turn.ClientTurnId, RootTurnId = turn.RootTurnId,
            }));
            cursor = page.NextCursor;
            if (cursor is not null && !seen.Add(cursor)) throw new IOException("Codex repeated a history cursor.");
        } while (cursor is not null);
        return result;
    }
    private async Task<List<ThreadItemEntry>> ReadItemsAsync(string threadId, CancellationToken token, List<Turn>? loadedTurns = null)
    {
        var result = new List<ThreadItemEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            ThreadItemsListResponse page;
            try
            {
                page = await _client!.ThreadItemsListAsync(new()
                {
                    ThreadId = threadId, Cursor = cursor is null ? null : new ThreadItemsListCursor.StringValue { Value = cursor },
                    Limit = 100, SortDirection = SortDirection.Asc,
                }, token).ConfigureAwait(false);
            }
            catch (CodexRpcException ex) when (ex.Code == -32601 && cursor is null)
            {
                // Some app-servers do not expose an item index until the thread has been written to disk.
                // Only a complete native history can establish the outcome of an earlier request.
                var turns = loadedTurns ?? await ReadTurnsAsync(threadId, token).ConfigureAwait(false);
                if (turns.Any(turn => turn.ItemsView != TurnItemsView.Full)) throw;
                return [.. turns.SelectMany(turn => turn.Items.Select(item => new ThreadItemEntry { TurnId = turn.Id, Item = item }))];
            }
            result.AddRange(page.Data); cursor = page.NextCursor;
            if (cursor is not null && !seen.Add(cursor)) throw new IOException("Codex repeated an item cursor.");
        } while (cursor is not null);
        return result;
    }
}
