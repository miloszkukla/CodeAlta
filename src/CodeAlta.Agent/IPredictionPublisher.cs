namespace CodeAlta.Agent;

// The host owns the attachment. It can discard an obsolete result or serialize its short publication with
// other session writes. The returned task owns the callback through completion, including after cancellation.
internal interface IPredictionPublisher
{
    // A provider can report a billed operation even after a new run supersedes the suggestion.
    Task PublishAsync(AgentRunId runId, Func<Task> publish, CancellationToken cancellationToken, Func<Task>? recordUsage = null);
}
