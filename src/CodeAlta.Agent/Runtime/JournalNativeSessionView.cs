using System.Runtime.CompilerServices;

namespace CodeAlta.Agent.Runtime;

// Missing original configuration permits inspection but never creates a replacement process or loop.
internal sealed class JournalNativeSessionView(ModelProviderId providerId, AgentNativeSessionBinding binding, IAgentSessionJournalStore store) : IAgentNativeSessionView
{
    public AgentNativeSessionBinding Binding => binding;
    public bool CanControl => false;
    public ModelProviderId ProviderId => providerId;
    public string SessionId => binding.SessionId;
    public string? WorkspacePath => binding.WorkingDirectory;
    public Task<AgentRunId> SendAsync(AgentSendOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException("Native child views accept input only through their original native owner.");
    public Task<AgentRunId> SteerAsync(AgentSteerOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException("Native child views cannot be steered.");
    public Task CompactAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException("Native child views cannot be compacted.");
    public Task AbortAsync(CancellationToken cancellationToken = default) => throw new InvalidOperationException("The original native owner is unavailable.");
    public Task<IReadOnlyList<AgentEvent>> GetHistoryAsync(CancellationToken cancellationToken = default) => store.ReadEventsAsync(SessionId, cancellationToken);
    public IDisposable Subscribe(Action<AgentEvent> handler) { ArgumentNullException.ThrowIfNull(handler); return new Subscription(); }
    public async IAsyncEnumerable<AgentEvent> StreamEventsAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var item in await GetHistoryAsync(cancellationToken).ConfigureAwait(false)) yield return item;
    }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    private sealed class Subscription : IDisposable { public void Dispose() { } }
}
