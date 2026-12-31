using CodeAlta.Agent.Runtime;

namespace CodeAlta.Agent;

// A value for one run. A separate strategy includes its choice of provider and model so that an outstanding
// prediction can be discarded if the user changes that choice. A null strategy disables suggestions.
internal abstract record AgentPromptSuggestionStrategy
{
    internal sealed record Inline(string Instructions) : AgentPromptSuggestionStrategy;

    internal abstract record Separate : AgentPromptSuggestionStrategy
    {
        internal virtual bool UsesProviderThread => false;
        internal virtual bool CanSampleThread(IAgentProviderThreadSampling sampler, AgentSessionState state) => true;
        internal virtual IPredictionEligibilityPolicy Eligibility => PredictionEligibilityPolicy.Default;

        internal abstract Task<AgentPredictionResult> PredictAsync(AgentPredictionInput input,
            Func<bool> isCurrent, CancellationToken cancellationToken);
    }
}

internal sealed record AgentPredictionInput(AgentRunId RunId, string? Model, string WorkingDirectory,
    AgentSessionState State, IReadOnlyList<AgentContentCompletedEvent> Messages, string? SessionModel = null, string? ReportedModel = null)
{
    // Valid only during the attached session's operation. A registry runtime may own a different connection.
    internal IAgentProviderThreadSampling? ThreadSampler { get; init; }
}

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
        => !confidential && !sandboxed && !send.IsProviderInitiated
            && !string.Equals(permissionMode, "plan", StringComparison.OrdinalIgnoreCase)
            && IsHumanInput(send.IsNonHumanCaller, send.IsRelayed && !send.IsPersonalMobile, send.SourceSessionId, send.Provenance);

    internal static bool IsHumanInput(AgentSteerOptions steer)
        => IsHumanInput(steer.IsNonHumanCaller, steer.IsRelayed && !steer.IsPersonalMobile, steer.SourceSessionId, steer.Provenance);

    internal static bool IsHumanInput(AgentContentCompletedEvent message)
        => !message.ContentId.StartsWith(AgentSessionTurn.ProviderPromptPrefix, StringComparison.Ordinal)
            && IsHumanInput(message.IsNonHumanCaller, message.IsUntrustedRelay, message.SourceSessionId, message.Provenance);

    private static bool IsHumanInput(bool nonHuman, bool untrustedRelay, string? sourceSessionId, string? provenance)
        => !nonHuman && !untrustedRelay && sourceSessionId is null
            && provenance is null or AgentPromptProvenance.UserAnswer or AgentPromptProvenance.UserReview;
}
