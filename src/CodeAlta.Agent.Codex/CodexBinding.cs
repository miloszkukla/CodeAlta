using System.Text.Json.Serialization;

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
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CodexBinding))]
internal partial class CodexRuntimeJsonContext : JsonSerializerContext;
