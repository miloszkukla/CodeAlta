using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;

namespace CodeAlta.Orchestration.Runtime;

public sealed partial class SessionRuntimeService
{
    // An idle event is eligible only when the live sampler explicitly deferred it. A durable claim precedes
    // sampling, so a failed request, an abstention, a restart or simultaneous opens cannot cause another draw.
    private async Task<ImportedTurn?> ClaimDeferredPredictionAsync(string id)
    {
        try
        {
            if (_managedPolicies.Current.SendRefusal is not null
                || _configStore.LoadGlobalPromptSuggestionSettings() is not
                    { Enabled: true, Mode: PromptSuggestionMode.Separate, CatchUpSampleRate: > 0 } settings
                || !TryHoldForWrite(id, out var lease)) return null;
            using (lease)
            {
                return await GetActorForWork(id).QueryAsync<ImportedTurn?>(async token =>
                {
                    if (OwnedSendActive?.Invoke(id) == true || _cloudWork.ContainsKey(id)
                        || await CatchUpRefusalAsync(id, token).ConfigureAwait(false) is not null) return null;
                    if (_entries.TryGetValue(id, out var entry))
                    {
                        if (entry.LastRunId is { } runId && entry.SideForkOpened is not > 0 && !entry.IsTerminated
                            && _configStore.LoadGlobalPromptSuggestionSettings() == settings)
                            await _agentHub.PredictOnOpenAsync(entry.SessionHandleId, runId, token).ConfigureAwait(false);
                        return null;
                    }
                    var store = _sessionViewCatalog.JournalStore.CreateSessionStore();
                    var page = await store.ReadHistoryTailPageAsync(id, null, token).ConfigureAwait(false);
                    var history = page.Entries.Select(static item => item.Event).ToArray();
                    if (page.TailOmitted || AgentSession.DeferredTurn(history) is not
                        { Kind: AgentSessionUpdateKind.Idle, RunId: { } run, DeferredPrediction: { } source } idle
                        || idle.SessionId != id) return null;
                    var session = await ResolveOwnedSessionBodyAsync(id, token, resolveAgentPrompt: false).ConfigureAwait(false);
                    if (session is null || session.Status == SessionViewStatus.Archived || session.Hidden
                        || IsNonUserDrivenSession(session) || _configStore.LoadGlobalPromptSuggestionSettings() != settings) return null;
                    var state = await store.GetStateAsync(id, token).ConfigureAwait(false);
                    var summary = await store.GetSessionSummaryAsync(id, token).ConfigureAwait(false);
                    if (state is not { ProviderBranch: null } || state.ProviderKey != session.ResolvedProviderKey
                        || state.ProviderTransferEventOffset != source.ProviderTransferEventOffset
                        || summary is not { PromptSuggestion: null } || summary.ProviderId != idle.ProviderId
                        || summary.ProviderKey != state.ProviderKey) return null;
                    var messages = AgentSession.PredictionHistory(history, run);
                    if (messages.LastOrDefault(static item => item.Kind == AgentContentKind.User)?.RunId != run) return null;
                    var input = new AgentPredictionInput(run, source.Model, session.WorktreeDirectory ?? session.WorkingDirectory,
                        state, messages, source.SessionModel, source.ReportedModel);
                    await store.AppendEventsAsync(summary.ProtocolFamily, state.ProviderKey, id, [AgentSession.PredictionClaim(idle)], token).ConfigureAwait(false);
                    var path = new AgentRuntimePathLayout(_catalogOptions.StateRoot).GetSessionFilePath(id, session.CreatedAt);
                    return JournalStamp.Read(path) is { } stamp ? new ImportedTurn(session, input, path, stamp, settings) : null;
                }, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception) { return null; } // A failed optional prediction must not stop opening the session.
    }
}
