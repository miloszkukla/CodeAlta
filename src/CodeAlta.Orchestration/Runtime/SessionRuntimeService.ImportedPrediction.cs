using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.Orchestration.Runtime.Memory;
using XenoAtom.Logging;

namespace CodeAlta.Orchestration.Runtime;

public sealed partial class SessionRuntimeService
{
    // Only a new import or an explicit, unclaimed local deferral supplies a candidate.
    // Absence of a saved suggestion may mean an abstention or an already billed request.
    private sealed record ImportedTurn(SessionViewDescriptor Session, AgentPredictionInput Input, string Path, JournalStamp Stamp,
        PromptSuggestionSettings Settings);

    private void CaptureImportedTurn(SessionViewDescriptor session, AgentExternalTurn turn,
        AgentExternalTurnJournal.Prepared prepared, Action<ImportedTurn> ready)
    {
        try
        {
            if (session.Hidden || IsNonUserDrivenSession(session) || _agentHub.SecretMasker is not { } masker
                || _configStore.LoadGlobalPromptSuggestionSettings() is not { Enabled: true, Mode: PromptSuggestionMode.Separate } settings) return;

            // A compaction or a turn ending in a tool request must not revive an earlier answer.
            if (turn.IsCompaction || turn.IsLocalCommand || turn.IsIncomplete || turn.TriggerText is not null || turn.Messages.Count < 2
                || turn.Messages[0].Role != AgentConversationRole.User || turn.Messages[^1].Role != AgentConversationRole.Assistant
                || turn.Messages[^1].Parts.LastOrDefault() is not AgentMessagePart.Text final || string.IsNullOrWhiteSpace(final.Value)) return;

            var messages = prepared.Events.OfType<AgentContentCompletedEvent>();
            var user = messages.LastOrDefault(static message => message.Kind == AgentContentKind.User);
            var answer = messages.LastOrDefault(static message => message.Kind == AgentContentKind.Assistant);
            if (answer is not { RunId: { } run } || user is null || user.RunId != run || !MemoryTranscriptExtractor.IsHumanUserEvent(user)
                || !user.ContentId.StartsWith(AgentSessionTurn.ExternalPromptPrefix, StringComparison.Ordinal)) return;

            // Unlike live events these come from another program. Apply the same masker to both text and details.
            var masked = masker.MaskEvents([user, answer]);
            var path = new AgentRuntimePathLayout(_catalogOptions.StateRoot).GetSessionFilePath(session.SessionId, session.CreatedAt);
            if (JournalStamp.Read(path) is not { } stamp) return;
            ready(new(session, new AgentPredictionInput(run, session.ModelId, session.WorktreeDirectory ?? session.WorkingDirectory,
                prepared.State, [.. masked.OfType<AgentContentCompletedEvent>()], SessionModel: session.ModelId,
                ReportedModel: turn.ReportedModel), path, stamp, settings));
        }
        catch (Exception) { /* Predicting is optional. The import is already committed. */ }
    }

    private readonly Dictionary<string, ImportedPrediction> _importedPredictions = new(StringComparer.OrdinalIgnoreCase);

    // Registration, cancellation and removal share _identityGate. The admitted catch-up owns the request until
    // the provider and all cancellation callbacks settle. Neither the session actor nor a new send joins them.
    private sealed class ImportedPrediction
    {
        internal readonly CancellationTokenSource Source = new(TimeSpan.FromSeconds(60));
        internal Task Cancellation { get; private set; } = Task.CompletedTask;
        internal void Cancel() { if (!Source.IsCancellationRequested) Cancellation = Source.CancelAsync(); }
    }

    private void CancelImportedPrediction(string id)
    {
        lock (_identityGate)
            if (_importedPredictions.Remove(id, out var pending)) pending.Cancel();
    }

    private async Task PredictImportedTurnAsync(ImportedTurn turn)
    {
        var session = turn.Session;
        var id = session.SessionId;
        ImportedPrediction pending;
        lock (_identityGate)
        {
            if (_disposed || _importedPredictions.ContainsKey(id)) return;
            _importedPredictions.Add(id, pending = new ImportedPrediction());
        }

        using var source = pending.Source;
        try
        {
            var token = source.Token;
            var key = session.ResolvedProviderKey;
            var version = _agentHub.GetProviderRegistrationVersion(key);
            var settings = turn.Settings;
            var strategy = new StandalonePromptPrediction(_agentHub, key,
                settings with { SampleRate = settings.CatchUpSampleRate ?? settings.SampleRate }, this);
            var lineage = await ReadConfidentialLineageAsync(session, token).ConfigureAwait(false);
            var space = await _spaceCatalog.ResolveSessionSpaceAsync(session.SpaceId, session.ProjectRef, token).ConfigureAwait(false);
            bool Current() => _managedPolicies.Current.SendRefusal is null && !token.IsCancellationRequested && !_forwarding.IsClosed && !_entries.ContainsKey(id)
                && !_transitions.ContainsKey(id) && OwnedSendActive?.Invoke(id) != true && !_cloudWork.ContainsKey(id)
                && JournalStamp.Read(turn.Path) == turn.Stamp && settings == _configStore.LoadGlobalPromptSuggestionSettings()
                && _agentHub.GetProviderRegistrationVersion(key) == version && IsProviderInSpace(key, space.Id)
                && lineage.IsConfidential(_configStore) == false;

            if (!Current() || !_agentHub.SelectionProviders.Any(provider => provider.IsEnabled && provider.ProviderId.Value == key)) return;
            if (await TryGetSessionSandboxAsync(id, token).ConfigureAwait(false) is not { } sandbox) return;
            var user = turn.Input.Messages.Last(static message => message.Kind == AgentContentKind.User);
            var send = new AgentSendOptions { Input = AgentInput.Text(user.Content), Provenance = user.Provenance,
                IsNonHumanCaller = user.IsNonHumanCaller, SourceSessionId = user.SourceSessionId };
            if (!strategy.Eligibility.Allows(send, ModeOrDefaults(session.PermissionMode, key), lineage.IsConfidential(_configStore) != false,
                sandbox.IsSandboxed, turn.Input.Model) || strategy.Eligibility.Sample() != PredictionTiming.Live || !Current()) return;

            var result = await strategy.PredictAsync(turn.Input, Current, token).ConfigureAwait(false);
            if (result.Usage is null && result.Suggestion is null) return;
            if (!TryHoldForWrite(id, out var lease)) return;
            using (lease)
            {
                await GetActorForWork(id).QueryAsync(async actorToken =>
                {
                    if (_forwarding.IsClosed || _transitions.ContainsKey(id) || _cloudWork.ContainsKey(id)) return false;
                    var store = _sessionViewCatalog.JournalStore.CreateSessionStore();
                    var state = await store.GetStateAsync(id, actorToken).ConfigureAwait(false);
                    var summary = await store.GetSessionSummaryAsync(id, actorToken).ConfigureAwait(false);
                    if (state is null || state.ProviderKey != key || state.ProviderTransferEventOffset != turn.Input.State.ProviderTransferEventOffset
                        || summary is null || summary.ProviderKey != key || summary.CreatedAt != session.CreatedAt) return false;

                    // An intervening send supersedes the suggestion but may already have attached a new writer.
                    // Give that writer the operation instead of appending behind its in-memory history.
                    var usage = result.UsageEvent(summary.ProviderId, id);
                    if (_entries.TryGetValue(id, out var entry))
                        return usage is not null && entry.ProviderKey == key && !entry.Attachment.IsRetiring && !entry.IsTerminated
                            && await _agentHub.RecordPredictionUsageAsync(entry.SessionHandleId, usage, turn.Input.RunId).ConfigureAwait(false);

                    List<AgentEvent> events = [];
                    if (usage is not null) events.AddRange(_agentHub.SecretMasker?.MaskEvents([usage]) ?? [usage]);
                    if (result.Suggestion is { } text && state.UpdatedAt == turn.Input.State.UpdatedAt
                        && summary.PromptSuggestion is null && Current() && _agentHub.SecretMasker?.Contains(text) != true)
                        events.Add(FileSystemAgentSessionStore.CreateSummarySnapshotEvent(
                            summary with { PromptSuggestion = text, PromptSuggestionRunId = turn.Input.RunId }));
                    if (events.Count == 0) return false;
                    await store.AppendEventsAsync(summary.ProtocolFamily, key, id, events, actorToken).ConfigureAwait(false);
                    PublishSessionLifecycleEvent(id);
                    return true;
                }, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (Exception)
        {
            if (LogManager.IsInitialized) LogManager.GetLogger("CodeAlta.Predictions").Warn($"Prompt prediction skipped run={turn.Input.RunId.Value} reason=import_failed");
        }
        finally
        {
            lock (_identityGate)
                if (_importedPredictions.GetValueOrDefault(id) == pending) _importedPredictions.Remove(id);
            try { await pending.Cancellation.ConfigureAwait(false); }
            catch (Exception) { /* A provider's cancellation callback failed. */ }
        }
    }
}
