using System.Text.Json;
using CodexMethods = CodeAlta.CodexAppServer.CodexMethods;

namespace CodeAlta.Codex;

internal static class CodexDispatch
{
    internal static CodexServerMessage? Read(string method, JsonElement parameters, CodexRequestId? id, CodexConnection connection)
        => (method, id.HasValue) switch
        {
            (CodexMethods.ItemCommandExecutionRequestApproval, true) => new CodexServerRequest<CommandExecutionRequestApprovalParams, CommandExecutionRequestApprovalResponse>(id!.Value, method, parameters, ReadApproval(connection, parameters), connection),
            (CodexMethods.ItemFileChangeRequestApproval, true) => new CodexServerRequest<FileChangeRequestApprovalParams, FileChangeRequestApprovalResponse>(id!.Value, method, parameters, connection.Deserialize<FileChangeRequestApprovalParams>(parameters), connection),
            (CodexMethods.ItemToolRequestUserInput, true) => new CodexServerRequest<ToolRequestUserInputParams, ToolRequestUserInputResponse>(id!.Value, method, parameters, connection.Deserialize<ToolRequestUserInputParams>(parameters), connection),
            (CodexMethods.McpServerElicitationRequest, true) => new CodexServerRequest<McpServerElicitationRequestParams, McpServerElicitationRequestResponse>(id!.Value, method, parameters, connection.Deserialize<McpServerElicitationRequestParams>(parameters), connection),
            (CodexMethods.ItemPermissionsRequestApproval, true) => new CodexServerRequest<PermissionsRequestApprovalParams, PermissionsRequestApprovalResponse>(id!.Value, method, parameters, connection.Deserialize<PermissionsRequestApprovalParams>(parameters), connection),
            (CodexMethods.ItemToolCall, true) => new CodexServerRequest<DynamicToolCallParams, DynamicToolCallContentItems>(id!.Value, method, parameters, ReadToolCall(connection, parameters), connection),
            (CodexMethods.Error, false) => new CodexNotification<ErrorNotification>(method, parameters, connection.Deserialize<ErrorNotification>(parameters)),
            (CodexMethods.ThreadStarted, false) => new CodexNotification<ThreadStartedNotification>(method, parameters, connection.Deserialize<ThreadStartedNotification>(parameters)),
            (CodexMethods.ThreadStatusChanged, false) => new CodexNotification<ThreadStatusChangedNotification>(method, parameters, connection.Deserialize<ThreadStatusChangedNotification>(parameters)),
            (CodexMethods.ThreadClosed, false) => new CodexNotification<ThreadClosedNotification>(method, parameters, connection.Deserialize<ThreadClosedNotification>(parameters)),
            (CodexMethods.ThreadTokenUsageUpdated, false) => new CodexNotification<ThreadTokenUsageUpdatedNotification>(method, parameters, connection.Deserialize<ThreadTokenUsageUpdatedNotification>(parameters)),
            (CodexMethods.TurnStarted, false) => new CodexNotification<TurnStartedNotification>(method, parameters, connection.Deserialize<TurnStartedNotification>(parameters)),
            (CodexMethods.TurnCompleted, false) => new CodexNotification<TurnCompletedNotification>(method, parameters, connection.Deserialize<TurnCompletedNotification>(parameters)),
            (CodexMethods.TurnDiffUpdated, false) => new CodexNotification<TurnDiffUpdatedNotification>(method, parameters, connection.Deserialize<TurnDiffUpdatedNotification>(parameters)),
            (CodexMethods.TurnPlanUpdated, false) => new CodexNotification<TurnPlanUpdatedNotification>(method, parameters, connection.Deserialize<TurnPlanUpdatedNotification>(parameters)),
            (CodexMethods.ItemStarted, false) => new CodexNotification<ItemStartedNotification>(method, parameters, connection.Deserialize<ItemStartedNotification>(parameters)),
            (CodexMethods.ItemCompleted, false) => new CodexNotification<ItemCompletedNotification>(method, parameters, connection.Deserialize<ItemCompletedNotification>(parameters)),
            (CodexMethods.ItemAgentMessageDelta, false) => new CodexNotification<AgentMessageDeltaNotification>(method, parameters, connection.Deserialize<AgentMessageDeltaNotification>(parameters)),
            (CodexMethods.ItemPlanDelta, false) => new CodexNotification<PlanDeltaNotification>(method, parameters, connection.Deserialize<PlanDeltaNotification>(parameters)),
            (CodexMethods.ItemCommandExecutionOutputDelta, false) => new CodexNotification<CommandExecutionOutputDeltaNotification>(method, parameters, connection.Deserialize<CommandExecutionOutputDeltaNotification>(parameters)),
            (CodexMethods.ItemCommandExecutionTerminalInteraction, false) => new CodexNotification<TerminalInteractionNotification>(method, parameters, connection.Deserialize<TerminalInteractionNotification>(parameters)),
            (CodexMethods.ItemFileChangeOutputDelta, false) => new CodexNotification<FileChangeOutputDeltaNotification>(method, parameters, connection.Deserialize<FileChangeOutputDeltaNotification>(parameters)),
            (CodexMethods.ItemFileChangePatchUpdated, false) => new CodexNotification<FileChangePatchUpdatedNotification>(method, parameters, connection.Deserialize<FileChangePatchUpdatedNotification>(parameters)),
            (CodexMethods.ItemMcpToolCallProgress, false) => new CodexNotification<McpToolCallProgressNotification>(method, parameters, connection.Deserialize<McpToolCallProgressNotification>(parameters)),
            (CodexMethods.ItemReasoningSummaryTextDelta, false) => new CodexNotification<ReasoningSummaryTextDeltaNotification>(method, parameters, connection.Deserialize<ReasoningSummaryTextDeltaNotification>(parameters)),
            (CodexMethods.ItemReasoningSummaryPartAdded, false) => new CodexNotification<ReasoningSummaryPartAddedNotification>(method, parameters, connection.Deserialize<ReasoningSummaryPartAddedNotification>(parameters)),
            (CodexMethods.ItemReasoningTextDelta, false) => new CodexNotification<ReasoningTextDeltaNotification>(method, parameters, connection.Deserialize<ReasoningTextDeltaNotification>(parameters)),
            (CodexMethods.ServerRequestResolved, false) => new CodexNotification<ServerRequestResolvedNotification>(method, parameters, connection.Deserialize<ServerRequestResolvedNotification>(parameters)),
            (CodexMethods.ThreadCompacted, false) => new CodexNotification<ContextCompactedNotification>(method, parameters, connection.Deserialize<ContextCompactedNotification>(parameters)),
            (CodexMethods.AccountUpdated, false) => new CodexNotification<AccountUpdatedNotification>(method, parameters, connection.Deserialize<AccountUpdatedNotification>(parameters)),
            (CodexMethods.AccountRateLimitsUpdated, false) => new CodexNotification<AccountRateLimitsUpdatedNotification>(method, parameters, connection.Deserialize<AccountRateLimitsUpdatedNotification>(parameters)),
            (CodexMethods.ModelRerouted, false) => new CodexNotification<ModelReroutedNotification>(method, parameters, connection.Deserialize<ModelReroutedNotification>(parameters)),
            _ => null
        };

    private static DynamicToolCallParams ReadToolCall(CodexConnection connection, JsonElement parameters)
    {
        var call = connection.Deserialize<DynamicToolCallParams>(parameters);
        if (string.IsNullOrWhiteSpace(call.ThreadId) || string.IsNullOrWhiteSpace(call.TurnId) ||
            string.IsNullOrWhiteSpace(call.Tool) || string.IsNullOrWhiteSpace(call.CallId) ||
            call.Arguments.ValueKind == JsonValueKind.Undefined)
            throw new JsonException("The dynamic tool call is incomplete.");
        return call;
    }

    private static CommandExecutionRequestApprovalParams ReadApproval(CodexConnection connection, JsonElement parameters)
    {
        try { return connection.Deserialize<CommandExecutionRequestApprovalParams>(parameters); }
        catch (JsonException) when (parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty("availableDecisions", out _))
        {
            // Unknown choices must cancel the approval, even when the list also contains a known choice.
            var request = System.Text.Json.Nodes.JsonNode.Parse(parameters.GetRawText())!.AsObject();
            request["availableDecisions"] = new System.Text.Json.Nodes.JsonArray();
            using var sanitized = JsonDocument.Parse(request.ToJsonString());
            return connection.Deserialize<CommandExecutionRequestApprovalParams>(sanitized.RootElement);
        }
    }
}
