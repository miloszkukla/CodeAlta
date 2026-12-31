namespace CodeAlta.Agent.Runtime;

/// <summary>Samples one reply on a temporary, provider-owned fork of a loaded thread.</summary>
/// <remarks>
/// The fork inherits the provider's context and settings. The provider must verify the latest finished
/// turn, leave the original thread unchanged and never run a tool requested by the sample. Implementations
/// must fail if they cannot sample that exact turn, without starting a replacement conversation.
/// </remarks>
public interface IAgentProviderThreadSampling
{
    /// <summary>Gets the final text, if any, and usage reported for the sample alone.</summary>
    /// <param name="state">The source session's state at the end of the turn to sample.</param>
    /// <param name="instructions">The prompt to add only to the temporary fork.</param>
    /// <param name="modelId">The sample model, or null to inherit the thread's model.</param>
    /// <param name="effort">A reasoning effort to request where supported.</param>
    /// <param name="cancellationToken">Cancels only this sample.</param>
    /// <returns>A response with no continuation or provider state to persist.</returns>
    /// <exception cref="NotSupportedException">The provider cannot sample this source.</exception>
    Task<AgentTurnResponse> SampleThreadAsync(AgentSessionState state, string instructions, string? modelId,
        AgentReasoningEffort? effort, CancellationToken cancellationToken);
}
