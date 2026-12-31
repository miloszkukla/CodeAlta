using System.Collections.Concurrent;
using System.Text.Json;
using CodeAlta.Agent.Runtime;
using CodeAlta.Agent.Runtime.Tools;
using CodeAlta.Codex;

namespace CodeAlta.Agent.Codex;

internal sealed partial class CodexSession
{
    private readonly ConcurrentDictionary<string, BridgeCall> _bridgeCalls = new(StringComparer.Ordinal);

    private static List<DynamicToolSpec> BridgeTools() =>
    [
        new DynamicToolSpec.NamespaceDynamicToolSpec
        {
            Name = "codealta", Description = "CodeAlta host tools. Discover tools and call them in the current run.",
            Tools =
            [
                new DynamicToolNamespaceTool { Type = "function", Name = "alta", Description = "Run the alta host command with its args array.", InputSchema = Schema("""{"type":"object","properties":{"args":{"type":"array","items":{"type":"string"}}},"required":["args"],"additionalProperties":false}""") },
                new DynamicToolNamespaceTool { Type = "function", Name = "list_tools", Description = "List currently activated host tools and their schemas, optionally filtered by prefix.", InputSchema = Schema("""{"type":"object","properties":{"prefix":{"type":"string"}},"additionalProperties":false}""") },
                new DynamicToolNamespaceTool { Type = "function", Name = "call_tool", Description = "Invoke a currently activated host tool by its registered name and arguments.", InputSchema = Schema("""{"type":"object","properties":{"name":{"type":"string"},"arguments":{"type":"object"}},"required":["name","arguments"],"additionalProperties":false}""") },
            ],
        },
    ];

    private static JsonElement Schema(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private async Task<bool> RegisterOwnedBridgeAsync(CodexServerRequest<DynamicToolCallParams, DynamicToolCallContentItems> request, CancellationToken token)
    {
        if (_attachmentRetired) return await RejectBridgeAsync(request, "The original CodeAlta run is detached.").ConfigureAwait(false);
        if (Owns(request.Parameters.ThreadId))
        {
            await RequestRunAsync(request.Parameters.ThreadId, request.Parameters.TurnId, token).ConfigureAwait(false);
            if (_attachmentRetired) return await RejectBridgeAsync(request, "The original CodeAlta run is detached.").ConfigureAwait(false);
            if (_turnAcknowledged is { } ready) await ready.Task.WaitAsync(options.ControlTimeout, token).ConfigureAwait(false);
        }
        return await RegisterBridgeAsync(request).ConfigureAwait(false);
    }

    private Task<bool> RegisterBridgeAsync(CodexServerRequest<DynamicToolCallParams, DynamicToolCallContentItems> request)
    {
        var parameters = request.Parameters;
        if (!Owns(parameters.ThreadId) || !_readingTurn || _run?.ExecutionToken.IsCancellationRequested == true ||
            _turnId is not null && parameters.TurnId != _turnId ||
            parameters.Namespace != "codealta" || parameters.Arguments.ValueKind != JsonValueKind.Object ||
            string.IsNullOrWhiteSpace(parameters.CallId) || parameters.TurnId.Length == 0)
            return RejectBridgeAsync(request, "The tool request is not owned by an active CodeAlta run.");
        string name;
        JsonElement arguments;
        switch (parameters.Tool)
        {
            case "alta" when parameters.Arguments.TryGetProperty("args", out var args) && args.ValueKind == JsonValueKind.Array &&
                args.EnumerateArray().All(static value => value.ValueKind == JsonValueKind.String) && parameters.Arguments.EnumerateObject().Count() == 1:
                name = "alta"; arguments = parameters.Arguments; break;
            case "list_tools" when parameters.Arguments.EnumerateObject().All(static property => property.Name == "prefix" && property.Value.ValueKind == JsonValueKind.String):
                name = "codealta_list_tools"; arguments = parameters.Arguments; break;
            case "call_tool" when parameters.Arguments.TryGetProperty("name", out var toolName) && toolName.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(toolName.GetString()) && parameters.Arguments.TryGetProperty("arguments", out var input) && input.ValueKind == JsonValueKind.Object && parameters.Arguments.EnumerateObject().Count() == 2:
                name = AgentToolBridge.GetRegisteredToolName(toolName.GetString()!); arguments = input; break;
            default:
                return RejectBridgeAsync(request, "The codealta function or its arguments are unsupported.");
        }
        var callId = CallId(parameters.TurnId, parameters.CallId);
        var call = new BridgeCall(callId, parameters, name, arguments, _run, request);
        if (!_bridgeCalls.TryAdd(callId, call))
        {
            var existing = _bridgeCalls[callId];
            if (existing.Name != name || !JsonElement.DeepEquals(existing.Arguments, arguments))
                return Task.FromException<bool>(new IOException("Codex reused a tool identity with different arguments."));
            return ReplyDuplicateAsync(existing, request);
        }
        return Task.FromResult(false);
    }

    private void RecordNativeDeliveries()
    {
        if (_binding is null) return;
        _binding = _binding with { Invocations = _binding.Invocations.Select(item => _bridgeCalls.TryGetValue(item.CallId, out var call) && call.NativeCompleted ? item with { NativeCompleted = true } : item).ToArray() };
    }

    private async Task<bool> ReplyDuplicateAsync(BridgeCall call, CodexServerRequest<DynamicToolCallParams, DynamicToolCallContentItems> request)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_readerLifetime!.Token, call.Owner?.ExecutionToken ?? CancellationToken.None);
        DynamicToolCallContentItems result;
        try { result = await call.CommittedReply.Task.WaitAsync(lifetime.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (call.Owner?.ExecutionToken.IsCancellationRequested == true || _attachmentRetired)
        {
            return await RejectBridgeAsync(request, "The duplicate request no longer has its original run owner.").ConfigureAwait(false);
        }
        if (_attachmentRetired || !ReferenceEquals(call.Owner, _run) || !_readingTurn || call.Parameters.TurnId != _turnId)
            return await RejectBridgeAsync(request, "The duplicate request no longer has its original run owner.").ConfigureAwait(false);
        await request.ReplyAsync(result, lifetime.Token).ConfigureAwait(false);
        return true;
    }

    private static async Task<bool> RejectBridgeAsync(CodexServerRequest<DynamicToolCallParams, DynamicToolCallContentItems> request, string message)
    {
        await request.ReplyAsync(new() { Success = false, ContentItems = [new DynamicToolCallOutputContentItem.InputTextDynamicToolCallOutputContentItem { Text = message }] }).ConfigureAwait(false);
        return true;
    }

    private void EnsureBridgeRun(BridgeCall call, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_request?.CommitProviderCheckpoint is null || !_readingTurn || call.Parameters.TurnId != _turnId ||
            !ReferenceEquals(call.Owner, _run) || _run?.ExecutionToken.IsCancellationRequested == true)
            throw new InvalidOperationException("The bridge request has no live durable run owner.");
    }

    private AgentToolDefinition ResolveBridge(AgentMessagePart.ToolCall call, BridgeCall bridge)
    {
        if (call.Name != bridge.Name || !JsonElement.DeepEquals(call.Arguments, bridge.Arguments)) throw new InvalidOperationException("The bridge call does not match its owned native request.");
        return new(new(bridge.Name, "A tool requested through the CodeAlta bridge.", ObjectSchema()), async (invocation, token) =>
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _ownerLifetime.Token);
            token = lifetime.Token;
            EnsureBridgeRun(bridge, token);
            var record = _binding!.Invocations.SingleOrDefault(item => item.CallId == call.CallId);
            if (record?.Result is { } observed) return observed;
            if (!bridge.IntentCommitted || bridge.Executed) throw new InvalidOperationException("The bridge attempt is uncertain; it cannot be executed automatically.");
            bridge.Executed = true;
            var registry = _run?.RunTools ?? invocation.RunTools;
            if (bridge.Parameters.Tool == "list_tools")
            {
                var prefix = bridge.Arguments.TryGetProperty("prefix", out var filter) ? filter.GetString()! : "";
                var tools = (registry?.Specifications() ?? AgentToolBridge.CreateDefinitionMap(_request!.Tools).Select(static tool => tool.Value.Spec with { Name = tool.Key }).ToArray())
                    .Where(tool => tool.Name.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
                return new(true, [new AgentToolResultItem.Text(JsonSerializer.Serialize(tools, CodexRuntimeJsonContext.Default.AgentToolSpecArray))]);
            }
            var definition = registry is not null ? registry.Find(bridge.Name) : AgentToolBridge.CreateDefinitionMap(_request!.Tools).GetValueOrDefault(bridge.Name);
            if (definition is null) return new(false, [new AgentToolResultItem.Text("The requested CodeAlta tool is not activated in this run.")], "Tool is not activated.");
            return await definition.Handler(invocation with { ToolName = definition.Spec.Name, Arguments = bridge.Arguments, RunTools = registry }, token).ConfigureAwait(false);
        });
    }

    internal async ValueTask BeforeToolAsync(AgentMessagePart.ToolCall call, CancellationToken token)
    {
        if (!_bridgeCalls.TryGetValue(call.CallId, out var bridge)) return;
        EnsureBridgeRun(bridge, token);
        var existing = _binding!.Invocations.SingleOrDefault(item => item.CallId == call.CallId);
        if (existing is not null)
        {
            if (existing.Name != call.Name || !JsonElement.DeepEquals(existing.Arguments, call.Arguments)) throw new IOException("Persisted bridge ownership does not match the request.");
            if (existing.Result is null) throw new InvalidOperationException("The prior bridge attempt is uncertain; automatic execution retry is disabled.");
            return;
        }
        var record = new CodexInvocation { CallId = call.CallId, ThreadId = bridge.Parameters.ThreadId, TurnId = bridge.Parameters.TurnId, Name = call.Name, NativeFunction = bridge.Parameters.Tool, Arguments = call.Arguments };
        await CommitInvocationAsync(record, token).ConfigureAwait(false);
        bridge.IntentCommitted = true;
    }

    internal async ValueTask AfterToolAsync(AgentMessagePart.ToolCall call, AgentToolResult result, CancellationToken token)
    {
        if (!_bridgeCalls.TryGetValue(call.CallId, out var bridge)) return;
        if (result.Origin != AgentToolResultOrigin.Observed) throw new InvalidOperationException("The bridge outcome is uncertain; no synthetic result was delivered to Codex.");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, bridge.Owner?.ExecutionToken ?? CancellationToken.None);
        token = lifetime.Token;
        EnsureBridgeRun(bridge, token);
        var record = _binding!.Invocations.Single(item => item.CallId == call.CallId);
        if (record.Result is null)
        {
            record = record with { Result = result, Reply = await ToNativeResultAsync(result, token).ConfigureAwait(false) };
            await CommitInvocationAsync(record, token).ConfigureAwait(false);
        }
        bridge.CommittedReply.TrySetResult(record.Reply!);
        await bridge.Request.ReplyAsync(record.Reply!, token).ConfigureAwait(false);
        await CommitInvocationAsync(record with { ReplyWritten = true, NativeCompleted = bridge.NativeCompleted }, token).ConfigureAwait(false);
    }

    private async ValueTask CommitInvocationAsync(CodexInvocation record, CancellationToken token)
    {
        await UpdateBindingAsync(binding => binding with { Invocations = [.. binding.Invocations.Where(item => item.CallId != record.CallId), record] }, _request, token).ConfigureAwait(false);
    }

    private static async Task<DynamicToolCallContentItems> ToNativeResultAsync(AgentToolResult result, CancellationToken token)
    {
        var items = new List<DynamicToolCallOutputContentItem>();
        foreach (var item in AgentToolDeferral.ReferencesAsText(result).Items)
        {
            items.Add(item switch
            {
                AgentToolResultItem.Text text => new DynamicToolCallOutputContentItem.InputTextDynamicToolCallOutputContentItem { Text = text.Value },
                AgentToolResultItem.Image image => new DynamicToolCallOutputContentItem.InputImageDynamicToolCallOutputContentItem { ImageUrl = $"data:{image.MediaType};base64,{image.Base64Data}" },
                AgentToolResultItem.LocalImage image => new DynamicToolCallOutputContentItem.InputImageDynamicToolCallOutputContentItem { ImageUrl = $"data:{image.MediaType};base64,{Convert.ToBase64String(await File.ReadAllBytesAsync(image.Path, token).ConfigureAwait(false))}" },
                AgentToolResultItem.ImageUrl image => new DynamicToolCallOutputContentItem.InputImageDynamicToolCallOutputContentItem { ImageUrl = image.Url },
                _ => throw new NotSupportedException("Unsupported bridge result content."),
            });
        }
        if (!result.Success && result.Error is { } error) items.Add(new DynamicToolCallOutputContentItem.InputTextDynamicToolCallOutputContentItem { Text = error });
        return new() { Success = result.Success, ContentItems = items };
    }

    private sealed class BridgeCall(string callId, DynamicToolCallParams parameters, string name, JsonElement arguments, AgentProviderRunContext? owner,
        CodexServerRequest<DynamicToolCallParams, DynamicToolCallContentItems> request)
    {
        internal string CallId { get; } = callId;
        internal DynamicToolCallParams Parameters { get; } = parameters;
        internal string Name { get; } = name;
        internal JsonElement Arguments { get; } = arguments;
        internal AgentProviderRunContext? Owner { get; } = owner;
        internal CodexServerRequest<DynamicToolCallParams, DynamicToolCallContentItems> Request { get; } = request;
        internal bool Exposed { get; set; }
        internal bool IntentCommitted { get; set; }
        internal bool Executed { get; set; }
        internal volatile bool NativeCompleted;
        internal TaskCompletionSource<DynamicToolCallContentItems> CommittedReply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
