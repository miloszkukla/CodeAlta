namespace CodeAlta.Agent.Runtime;

/// <summary>Samples one reply on a temporary, provider-owned fork of a loaded thread.</summary>
/// <remarks>
/// The fork inherits the provider's context and settings. The provider must verify the latest finished
/// turn, leave the original thread unchanged and never dispatch a local tool from the sample. Implementations
/// must fail if they cannot sample that exact turn, without starting a replacement conversation.
/// </remarks>
public interface IAgentProviderThreadSampling
{
    /// <summary>Checks an attached thread without starting a process or sending a request.</summary>
    /// <param name="state">The source session's state at the end of the turn to sample.</param>
    /// <param name="allowWebSearch">Whether the sample may inherit provider-hosted web search.</param>
    /// <returns>False if the thread is unavailable or cannot honor the requested restrictions.
    /// The provider must verify the source and restrictions again when starting the sample.</returns>
    bool CanSampleThread(AgentSessionState state, bool allowWebSearch) => true;

    /// <summary>Lists available sample models without opening a new process or conversation.</summary>
    /// <param name="state">The loaded session whose provider would run the sample.</param>
    /// <param name="cancellationToken">Cancels model discovery.</param>
    /// <returns>The models the provider can validate for an explicit override.</returns>
    Task<IReadOnlyList<AgentModelInfo>> GetSamplingModelsAsync(AgentSessionState state, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<AgentModelInfo>>(this is IAgentProviderPromptPredictions supported
            ? supported.KnownPredictionModels(null) : []);

    /// <summary>Gets the final text, if any, and usage reported for the sample alone.</summary>
    /// <param name="state">The source session's state at the end of the turn to sample.</param>
    /// <param name="instructions">The prompt to add only to the temporary fork.</param>
    /// <param name="modelId">The sample model, or null to inherit the thread's model.</param>
    /// <param name="effort">A reasoning effort to request where supported.</param>
    /// <param name="allowWebSearch">Whether the sample may inherit provider-hosted web search.
    /// When false, skip any sample for which the provider cannot disable search.</param>
    /// <param name="cancellationToken">Cancels only this sample.</param>
    /// <returns>A response with no continuation or provider state to persist.</returns>
    /// <exception cref="NotSupportedException">The provider cannot sample this source.</exception>
    Task<AgentTurnResponse> SampleThreadAsync(AgentSessionState state, string instructions, string? modelId,
        AgentReasoningEffort? effort, bool allowWebSearch, CancellationToken cancellationToken);
}
