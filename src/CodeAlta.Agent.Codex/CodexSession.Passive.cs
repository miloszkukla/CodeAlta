using System.Text.Json;
using System.Threading.Channels;
using CodeAlta.Agent.Runtime;
using CodeAlta.Codex;

namespace CodeAlta.Agent.Codex;

internal sealed partial class CodexSession
{
    private Channel<CodexServerMessage>? _passiveMessages;
    private readonly Dictionary<string, CodexOwnerLeases.Lease> _passiveTurns = new(StringComparer.Ordinal);
    private readonly HashSet<string> _passiveFinishedTurns = new(StringComparer.Ordinal);
    private Task? _passiveProjector;
    private bool _passiveAdvanced;

    private bool RoutePassiveRoot(CodexServerMessage message)
    {
        if (!_attachmentRetired || !Owns(MessageThreadId(message) ?? "")) return false;
        // Already retained commands have their own durable projector and output consumer.
        if (message is CodexNotification<CommandExecutionOutputDeltaNotification> output &&
            _nativeTools.TryGetValue(CallId(output.Parameters.TurnId, output.Parameters.ItemId), out var tool) && tool.Deferred) return false;
        if (message is CodexNotification<ItemCompletedNotification> completed && NativeItemId(completed.Parameters.Item) is { } id &&
            _nativeTools.TryGetValue(CallId(completed.Parameters.TurnId, id), out var finishing) && finishing.Deferred) return false;
        lock (_noticeGate)
        {
            if (message is CodexNotification<TurnCompletedNotification> terminal && terminal.Parameters.Turn.Id == _turnId)
            {
                _terminalObserved = terminal.Parameters.Turn.Id;
                _turnCompleted?.TrySetResult(terminal.Parameters.Turn);
            }
            if (message is CodexNotification<TurnStartedNotification> started)
            {
                _passiveAdvanced = true;
                if (_passiveFinishedTurns.Contains(started.Parameters.Turn.Id)) return true;
                if (!_passiveTurns.ContainsKey(started.Parameters.Turn.Id))
                    _passiveTurns.Add(started.Parameters.Turn.Id, Leases.Acquire(CodexOwnerLeases.Kind.Operation));
            }
            _passiveMessages ??= Channel.CreateBounded<CodexServerMessage>(1024);
            _passiveProjector ??= ProjectPassiveAsync();
        }
        if (!_passiveMessages!.Writer.TryWrite(message)) throw new IOException("The retired Codex owner buffer overflowed.");
        var denial = DenyUnownedAsync(message);
        if (denial is not null) TrackReply(ObserveReplyAsync(denial, message, _messages!), message);
        return true;
    }

    private async Task ProjectPassiveAsync()
    {
        try { await ProjectPassiveCoreAsync().ConfigureAwait(false); }
        catch (OperationCanceledException) when (_ownerLifetime.IsCancellationRequested) { }
    }

    private async Task ProjectPassiveCoreAsync()
    {
        var identities = new HashSet<string>(StringComparer.Ordinal);
        if (_persistence is { } original)
            foreach (var raw in (await original.Store.ReadEventsAsync(sessionId, _ownerLifetime.Token).ConfigureAwait(false)).OfType<AgentRawEvent>())
                if (raw.BackendEventType.StartsWith("codex.retiredRoot.", StringComparison.Ordinal) && raw.Raw.Deserialize(CodexRuntimeJsonContext.Default.CodexRetiredProjection) is { } stored && stored.OwnerId == OwnerId)
                    if (PassiveIdentity(raw.BackendEventType["codex.retiredRoot.".Length..], stored.Parameters) is { } identity) identities.Add(identity);
        await foreach (var message in _passiveMessages!.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            var identity = PassiveIdentity(message.Method, message.RawParameters);
            if ((identity is null || identities.Add(identity)) && _persistence is { } context)
                await context.Store.AppendEventsAsync(context.Provider.ProtocolFamily, context.Provider.ProviderKey, sessionId,
                    [new AgentRawEvent(context.ProviderId, sessionId, DateTimeOffset.UtcNow, "codex.retiredRoot." + message.Method,
                        JsonSerializer.SerializeToElement(new CodexRetiredProjection(OwnerId, message.RawParameters), CodexRuntimeJsonContext.Default.CodexRetiredProjection))], _ownerLifetime.Token).ConfigureAwait(false);
            if (message is CodexNotification<TurnCompletedNotification> terminal)
            {
                await PersistPassiveCheckpointAsync().ConfigureAwait(false);
                lock (_noticeGate)
                {
                    _passiveFinishedTurns.Add(terminal.Parameters.Turn.Id);
                    if (_passiveTurns.Remove(terminal.Parameters.Turn.Id, out var lease)) lease.Dispose();
                }
            }
        }
    }

    private static string? PassiveIdentity(string method, JsonElement parameters)
        => method is "turn/started" or "turn/completed" or "item/started" or "item/completed" ? method + ":" + parameters.GetRawText() : null;

    private ValueTask PersistPassiveCheckpointAsync()
        => _binding is null ? ValueTask.CompletedTask : UpdateBindingAsync(static binding => binding, null, _ownerLifetime.Token);

    private static Task<bool>? DenyUnownedAsync(CodexServerMessage message) => message switch
    {
        CodexServerRequest<DynamicToolCallParams, DynamicToolCallContentItems> request => RejectBridgeAsync(request, "The original CodeAlta run is detached; host effects are unavailable."),
        CodexServerRequest<CommandExecutionRequestApprovalParams, CommandExecutionRequestApprovalResponse> request => ReplyAsync(request, new() { Decision = new CommandExecutionApprovalDecision.Cancel() }),
        CodexServerRequest<FileChangeRequestApprovalParams, FileChangeRequestApprovalResponse> request => ReplyAsync(request, new() { Decision = FileChangeApprovalDecision.Cancel }),
        CodexServerRequest<PermissionsRequestApprovalParams, PermissionsRequestApprovalResponse> request => ReplyAsync(request, new() { Permissions = new() }),
        CodexServerRequest<ToolRequestUserInputParams, ToolRequestUserInputResponse> request => ReplyAsync(request, new() { Answers = [] }),
        CodexServerRequest<McpServerElicitationRequestParams, McpServerElicitationRequestResponse> request => ReplyAsync(request, new() { Action = McpServerElicitationAction.Cancel }),
        _ => null,
    };

    private static async Task<bool> ReplyAsync<T, R>(CodexServerRequest<T, R> request, R response)
    {
        await request.ReplyAsync(response).ConfigureAwait(false);
        return true;
    }

    private static string? MessageThreadId(CodexServerMessage message)
        => message.RawParameters.ValueKind == JsonValueKind.Object && message.RawParameters.TryGetProperty("threadId", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString()
            : message is CodexNotification<ThreadStartedNotification> started ? started.Parameters.Thread.Id : null;
}

internal sealed record CodexRetiredProjection(string OwnerId, JsonElement Parameters);
