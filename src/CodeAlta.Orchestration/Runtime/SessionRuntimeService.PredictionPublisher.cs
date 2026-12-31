using CodeAlta.Agent;

namespace CodeAlta.Orchestration.Runtime;

public sealed partial class SessionRuntimeService
{
    // An idle attachment can be replaced while its prediction is running. Provider selection and external-turn
    // catch-up commit the new journal on the actor before retiring the old attachment. Checking its creating
    // transition here keeps a late summary from overwriting that commit, even before retirement signals abort.
    private sealed class PredictionPublisher(SessionRuntimeService runtime, string sessionId, Task ticket, string providerKey)
        : IPredictionPublisher
    {
        public async Task PublishAsync(AgentRunId runId, Func<Task> publish, CancellationToken cancellationToken, Func<Task>? recordUsage = null)
        {
            if (recordUsage is null && cancellationToken.IsCancellationRequested) return;
            if (!runtime.TryGetActorForWork(sessionId, out var actor) || actor is null) return;

            // Cancellation can veto a queued publication, but must never abandon a write that has started.
            // Retirement joins the prediction outside the mailbox, as it does for provider event forwarding.
            await actor.QueryAsync(async _ =>
            {
                if (runtime._forwarding.IsClosed
                    || runtime._transitions.ContainsKey(sessionId) || !runtime._entries.TryGetValue(sessionId, out var entry)
                    || !ReferenceEquals(entry.PublishedBy, ticket) || entry.Attachment.IsRetiring || entry.IsTerminated
                    || entry.ProviderKey != providerKey) return false;

                if (recordUsage is not null) await recordUsage().ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested || entry.HasActiveRun || entry.LastRunId != runId) return false;
                await publish().ConfigureAwait(false);
                return true;
            }, CancellationToken.None).ConfigureAwait(false);
        }
    }
}
