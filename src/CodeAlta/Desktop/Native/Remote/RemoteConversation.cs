using System.Runtime.CompilerServices;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Desktop.Fleet;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Desktop.Native;

/// <summary>Keep the machine identity with the session, even when two machines list the same session ID.</summary>
internal sealed class RemoteConversation(RemoteSessionHost machine, string sessionId)
{
    internal string MachineId => machine.Machine.DeviceId;
    internal string Id => sessionId;
    internal bool CanDrive => machine.Listing.Info?.Permissions.Contains("drive") == true;
    internal SessionRuntimeCurrentState? State { get; private set; }

    internal async Task<OwnedSessionCommandResult> SendAsync(string text, IReadOnlyList<string> paths, CancellationToken token)
    {
        var selection = machine.SelectionChoices(sessionId)
            ?? throw new InvalidOperationException("The machine no longer lists this session.");
        if (paths.Count > 0 && selection.RemoteAttachments != true)
            throw new InvalidOperationException("This machine does not accept attachments.");
        var files = paths.Count == 0 ? null : await NativeSessions.ReadAttachmentsAsync(paths, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        // Send bytes, never this computer's file references. The node checks the selected provider.
        var request = new OwnedTextSendRequest(Guid.NewGuid().ToString("N"), sessionId, text)
        {
            Selection = selection.Current, Images = files,
        };
        return await CompleteAsync(machine.AdmitSend(request, token), token).ConfigureAwait(false);
    }

    internal Task<OwnedSessionCommandResult> StopAsync(CancellationToken token)
    {
        // Bind to the displayed run. Re-reading the current run here could stop its replacement.
        if (State is not { Entry: { ActiveRunId: { } run } entry } state)
            throw new InvalidOperationException("This session has no running turn.");
        var request = new OwnedAbortRunRequest(Guid.NewGuid().ToString("N"), sessionId, state.RuntimeInstanceId, entry.AttachmentGeneration, run);
        return CompleteAsync(machine.AdmitAbortRun(request, token), token);
    }

    private static async Task<OwnedSessionCommandResult> CompleteAsync(OwnedSessionCommandAdmission admission, CancellationToken token)
    {
        if (admission.Receipt is not { } receipt) throw new InvalidOperationException("The machine is not connected.");
        return await receipt.Completion.WaitAsync(token).ConfigureAwait(false);
    }

    internal async IAsyncEnumerable<NativeConversation> WatchAsync(int limit, [EnumeratorCancellation] CancellationToken token)
    {
        var history = new NativeHistory();
        var requests = new NativeRequests(machine, sessionId);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        await using var stream = machine.ObserveDisplayAsync(sessionId, lifetime.Token).GetAsyncEnumerator();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        var tick = timer.WaitForNextTickAsync(lifetime.Token).AsTask();
        var next = stream.MoveNextAsync().AsTask();
        NativeRequest? request = null;
        RuntimeDisplaySession? display = null;
        var refresh = true;
        try
        {
            while (true)
            {
                if (!refresh) await Task.WhenAny(next, tick).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (next.IsCompleted)
                {
                    if (!await next.ConfigureAwait(false)) yield break;
                    var snapshot = stream.Current.Snapshot;
                    var previous = display?.Lifecycle;
                    display = snapshot.Sessions.Length == 0 ? null : snapshot.Sessions[0];
                    refresh |= previous != display?.Lifecycle;
                    next = stream.MoveNextAsync().AsTask();
                }
                if (tick.IsCompleted)
                {
                    if (!await tick.ConfigureAwait(false)) yield break;
                    tick = timer.WaitForNextTickAsync(lifetime.Token).AsTask();
                    refresh = true;
                }
                if (refresh)
                {
                    // Requests and the durable journal can change independently of the live display.
                    refresh = false;
                    try { history = await history.UpdateAsync(machine, sessionId, limit, token).ConfigureAwait(false); }
                    catch (AgentSessionHistoryException error) when (error.Code == "history_changed") { }
                    State = await machine.ReadRuntimeStateAsync(sessionId, token).ConfigureAwait(false);
                    request = CanDrive ? await requests.ReadAsync(token).ConfigureAwait(false) : null;
                }
                var busy = State?.Entry?.ActiveRunId is not null || State?.Entry?.QueueDrainInProgress == true;
                yield return new(history.MessagesWithLive(display, busy, null), busy, request, history.HasEarlier, display?.QueuedPromptCount ?? 0);
            }
        }
        finally
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            try { await next.ConfigureAwait(false); }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        }
    }
}
