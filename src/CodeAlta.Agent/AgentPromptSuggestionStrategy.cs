using CodeAlta.Agent.Runtime;

namespace CodeAlta.Agent;

// A value for one run. A separate strategy includes its choice of provider and model so that an outstanding
// prediction can be discarded if the user changes that choice. A null strategy disables suggestions.
internal abstract record AgentPromptSuggestionStrategy
{
    internal sealed record Inline(string Instructions) : AgentPromptSuggestionStrategy;

    internal abstract record Separate : AgentPromptSuggestionStrategy
    {
        internal virtual IPredictionEligibilityPolicy Eligibility => PredictionEligibilityPolicy.Default;

        internal abstract Task<AgentPredictionResult> PredictAsync(AgentPredictionInput input,
            Func<bool> isCurrent, CancellationToken cancellationToken);
    }
}

internal sealed record AgentPredictionInput(AgentRunId RunId, string? Model, string WorkingDirectory,
    AgentSessionState State, IReadOnlyList<AgentContentCompletedEvent> Messages, string? SessionModel = null, string? ReportedModel = null);

internal readonly record struct AgentPredictionResult(string? Suggestion, AgentOperationUsageSnapshot? Usage = null)
{
    internal const string Initiator = "prompt-prediction";

    internal AgentSessionUpdateEvent? UsageEvent(ModelProviderId providerId, string sessionId)
    {
        if (Usage is not { } operation) return null;
        var now = DateTimeOffset.UtcNow;
        var usage = new AgentSessionUsage(LastOperation: operation with
        {
            Initiator = Initiator, IsTemporaryOverride = true, Label = "Prompt prediction"
        }, Scope: AgentUsageScope.LastOperation, Source: AgentUsageSource.ProviderUsage, UpdatedAt: now);
        return new AgentSessionUpdateEvent(providerId, sessionId, now, null, AgentSessionUpdateKind.UsageUpdated, null, Usage: usage);
    }
}

internal interface IPredictionEligibilityPolicy
{
    bool Allows(AgentSendOptions send, string? permissionMode, bool confidential, bool sandboxed, string? model);

    // Sample only after eligibility. A deferred turn must never have reached a prediction provider.
    PredictionTiming Sample() => PredictionTiming.Live;
    bool SampleOnOpen() => false;
}

internal enum PredictionTiming { Skip, Live, OnOpen }

internal sealed class PredictionEligibilityPolicy : IPredictionEligibilityPolicy
{
    internal static readonly PredictionEligibilityPolicy Default = new();

    // A standalone provider cannot inherit the process host of a sandboxed turn. Never silently run outside it.
    public bool Allows(AgentSendOptions send, string? permissionMode, bool confidential, bool sandboxed, string? model)
        => !confidential && !sandboxed && !send.IsNonHumanCaller && !send.IsRelayed && !send.IsProviderInitiated
            && send.SourceSessionId is null && !string.Equals(permissionMode, "plan", StringComparison.OrdinalIgnoreCase)
            && send.Provenance is null or AgentPromptProvenance.UserAnswer or AgentPromptProvenance.UserReview;
}
