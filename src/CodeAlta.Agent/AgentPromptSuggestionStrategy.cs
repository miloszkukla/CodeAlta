namespace CodeAlta.Agent;

// A value for one run. A separate strategy includes its choice of provider and model so that an outstanding
// prediction can be discarded if the user changes that choice. A null strategy disables suggestions.
internal abstract record AgentPromptSuggestionStrategy
{
    internal sealed record Inline(string Instructions) : AgentPromptSuggestionStrategy;

    internal abstract record Separate : AgentPromptSuggestionStrategy
    {
        internal abstract Task<string?> PredictAsync(string? model, string workingDirectory,
            IReadOnlyList<AgentContentCompletedEvent> messages, Func<bool> isCurrent, CancellationToken cancellationToken);
    }
}
