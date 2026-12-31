using CodeAlta.Agent.Runtime;

namespace CodeAlta.Agent;

/// <summary>Durable ownership of a provider-created child, which shares its original owner's process.</summary>
public sealed record AgentNativeSessionBinding
{
    /// <summary>The stable local child session identifier.</summary>
    public required string SessionId { get; init; }
    /// <summary>The immutable process owner identifier.</summary>
    public required string RootOwnerId { get; init; }
    /// <summary>The local session that originally owned the process.</summary>
    public required string RootSessionId { get; init; }
    /// <summary>The original native root thread.</summary>
    public required string RootThreadId { get; init; }
    /// <summary>The native session shared by the verified ancestry.</summary>
    public required string NativeSessionId { get; init; }
    /// <summary>The immediate local parent session.</summary>
    public required string ParentSessionId { get; init; }
    /// <summary>The immediate native parent thread.</summary>
    public required string ParentThreadId { get; init; }
    /// <summary>The observed spawning turn; null while its provenance remains unproven.</summary>
    public string? ParentTurnId { get; init; }
    /// <summary>The native child thread.</summary>
    public required string ThreadId { get; init; }
    /// <summary>The original configured provider key.</summary>
    public required string ProviderKey { get; init; }
    /// <summary>The child's native working directory.</summary>
    public required string WorkingDirectory { get; init; }
    /// <summary>The original root's catalog directory, independent of the child's native workspace.</summary>
    public string? RootWorkingDirectory { get; init; }
}

/// <summary>Prepares child-scoped tools and interactions and attaches a passive native view to its host.</summary>
public sealed class AgentNativeChildHost
{
    /// <summary>Builds the child's own context; captured parent tool closures must not be reused.</summary>
    public required Func<AgentNativeSessionBinding, CancellationToken, Task<AgentSessionCreateOptions>> PrepareAsync { get; init; }
    /// <summary>Optionally binds a child-scoped execution and interactions to the exact native turn.</summary>
    public Func<AgentNativeSessionBinding, AgentRunId, CancellationToken, Task<AgentSessionCreateOptions>>? PrepareTurnAsync { get; init; }
    /// <summary>Joins interaction cleanup for that exact child turn before releasing its execution.</summary>
    public Func<AgentNativeSessionBinding, AgentRunId, Task>? TurnClosedAsync { get; init; }
    /// <summary>Completes host attachment and subscriptions before native child callbacks are released.</summary>
    public Func<IAgentSession, AgentSessionSummary, CancellationToken, Task>? AttachedAsync { get; init; }
}

/// <summary>A journal-backed native view with history and targeted stop, without an independent agent loop.</summary>
public interface IAgentNativeSessionView : IAgentSession
{
    /// <summary>Gets the immutable original ownership binding.</summary>
    AgentNativeSessionBinding Binding { get; }
    /// <summary>Gets whether the original owner is available for targeted controls.</summary>
    bool CanControl { get; }
}
