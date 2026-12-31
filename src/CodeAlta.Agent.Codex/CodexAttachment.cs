using CodeAlta.Agent.Runtime;

namespace CodeAlta.Agent.Codex;

internal sealed class CodexAttachment(CodexSession owner, CodexOwnerLeases.Lease lease, AgentProviderSessionContext? context)
{
    internal CodexSession Owner { get; } = owner;
    internal AgentProviderSessionContext? Context { get; } = context;
    internal CodexOwnerLeases.Lease Lease { get; } = lease;
}
