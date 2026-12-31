using System.Text.Json.Serialization;
using System.Text.Json;
using CodeAlta.Codex;

namespace CodeAlta.Agent.Codex;

internal sealed record CodexBinding
{
    public string OwnerId { get; init; } = Guid.CreateVersion7().ToString();
    public required string ThreadId { get; init; }
    public IReadOnlyList<AgentNativeSessionBinding> Children { get; init; } = [];
    public required string InstructionsHash { get; init; }
    public string? DeveloperInstructions { get; init; }
    public string? PendingInstructions { get; init; }
    public required string HistoryHash { get; init; }
    public int HistoryMessages { get; init; }
    public int Users { get; init; }
    public string? TurnId { get; init; }
    public string? InputAttemptId { get; init; }
    public bool InputPending { get; init; }
    public bool BootstrapAcknowledged { get; init; }
    public int PendingUsers { get; init; }
    public int? InputTargetUsers { get; init; }
    public bool CompactionPending { get; init; }
    public string? RecoveryBlockedReason { get; init; }
    public IReadOnlyList<CodexAcceptedInput> AcceptedInputs { get; init; } = [];
    public IReadOnlyList<CodexInvocation> Invocations { get; init; } = [];
    public IReadOnlyList<CodexRetainedCommand> RetainedCommands { get; init; } = [];
}

internal sealed record CodexRetainedCommand(string CallId, string TurnId, string ItemId, string ProcessId, bool FinalObserved = false);

internal sealed record CodexAcceptedInput
{
    public required string ClientMessageId { get; init; }
    public required string TurnId { get; init; }
    public required AgentInput Input { get; init; }
    public bool Accepted { get; init; }
    public bool Journaled { get; init; }
}

internal sealed record CodexInvocation
{
    public required string CallId { get; init; }
    public required string ThreadId { get; init; }
    public required string TurnId { get; init; }
    public required string Name { get; init; }
    public string? NativeFunction { get; init; }
    public required JsonElement Arguments { get; init; }
    public AgentToolResult? Result { get; init; }
    public DynamicToolCallContentItems? Reply { get; init; }
    public bool ReplyWritten { get; init; }
    public bool NativeCompleted { get; init; }
    public string? RecoveryItemId { get; init; }
    public JsonElement? RecoveryOutput { get; init; }
    public bool RecoveryAttempted { get; init; }
    public bool RecoveryDelivered { get; init; }
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(System.Text.Json.Nodes.JsonObject))]
[JsonSerializable(typeof(CodexRetiredProjection))]
[JsonSerializable(typeof(CodexBinding))]
[JsonSerializable(typeof(AgentToolSpec[]))]
[JsonSerializable(typeof(CodexOwnerCheckpoint))]
[JsonSerializable(typeof(AgentInputItem.Text), TypeInfoPropertyName = "InputText")]
[JsonSerializable(typeof(AgentInputItem.ImageUrl), TypeInfoPropertyName = "InputImageUrl")]
[JsonSerializable(typeof(AgentInputItem.LocalImage), TypeInfoPropertyName = "InputLocalImage")]
internal partial class CodexRuntimeJsonContext : JsonSerializerContext;
