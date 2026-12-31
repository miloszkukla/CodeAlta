namespace CodeAlta.Agent;

// The host owns the attachment. It can discard an obsolete result or serialize its short publication with
// other session writes. The returned task owns the callback through completion, including after cancellation.
internal interface IPredictionPublisher
{
    Task PublishAsync(AgentRunId runId, Func<Task> publish, CancellationToken cancellationToken);
}
