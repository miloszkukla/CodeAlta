using System.Text.Json.Serialization;
using System.Text.Json;
using CodeAlta.Codex;

namespace CodeAlta.Agent.Codex;

internal sealed record CodexBinding
{
    public required string ThreadId { get; init; }
    public required string InstructionsHash { get; init; }
    public required string HistoryHash { get; init; }
    public int HistoryMessages { get; init; }
    public int Users { get; init; }
    public string? TurnId { get; init; }
    public string? InputAttemptId { get; init; }
    public bool InputPending { get; init; }
    public bool BootstrapAcknowledged { get; init; }
    public IReadOnlyList<CodexInvocation> Invocations { get; init; } = [];
}

internal sealed record CodexInvocation
{
    public required string CallId { get; init; }
    public required string ThreadId { get; init; }
    public required string TurnId { get; init; }
    public required string Name { get; init; }
    public required JsonElement Arguments { get; init; }
    public AgentToolResult? Result { get; init; }
    public DynamicToolCallResponse? Reply { get; init; }
    public bool ReplyWritten { get; init; }
    public bool NativeCompleted { get; init; }
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CodexBinding))]
[JsonSerializable(typeof(AgentToolSpec[]))]
internal partial class CodexRuntimeJsonContext : JsonSerializerContext;
