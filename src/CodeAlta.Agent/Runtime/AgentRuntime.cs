using System.Text.Json;
using CodeAlta.Agent.ModelCatalog;
using XenoAtom.Logging;

namespace CodeAlta.Agent.Runtime;

/// <summary>
/// CodeAlta-owned session runtime for provider-backed raw-API sessions.
/// </summary>
public sealed class AgentRuntime : IAsyncDisposable
{
    private static readonly Logger Logger = LogManager.GetLogger("CodeAlta.Agent.Runtime");
    private readonly AgentRuntimeOptions _options;
    private readonly object _storeLock = new();
    private readonly AgentRuntimePathLayout _layout;
    private readonly IReadOnlyDictionary<string, AgentRuntimeProviderRegistration> _providersByKey;
    private readonly Dictionary<string, IReadOnlyList<AgentModelInfo>> _modelCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly AgentSessionJournalFile _journalFile;
    private FileSystemAgentSessionStore? _store;
    private bool _started;

    /// <summary>
    /// Initializes a new instance of the <see cref="AgentRuntime"/> class.
    /// </summary>
    /// <param name="providerId">The provider identifier persisted in legacy backend-id fields.</param>
    /// <param name="displayName">The user-facing runtime name.</param>
    /// <param name="options">Runtime options.</param>
    /// <exception cref="ArgumentException">The display name is empty, no provider is registered, or the options name no state root path.</exception>
    public AgentRuntime(
        ModelProviderId providerId,
        string displayName,
        AgentRuntimeOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        ArgumentNullException.ThrowIfNull(options);
        if (options.Providers is not { Count: > 0 })
        {
            throw new ArgumentException("At least one provider registration is required.", nameof(options));
        }

        ProviderId = new ModelProviderId(providerId.Value);
        DisplayName = displayName.Trim();
        _options = options;
        // No default: a caller that forgets the root must not write session journals into the user's profile.
        if (string.IsNullOrWhiteSpace(options.StateRootPath))
        {
            throw new ArgumentException("The agent runtime requires a state root path.", nameof(options));
        }

        _layout = new AgentRuntimePathLayout(options.StateRootPath);
        _journalFile = options.JournalFile ?? new AgentSessionJournalFile();
        _providersByKey = options.Providers.ToDictionary(
            static provider => provider.Provider.ProviderKey,
            StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Gets the provider identifier as stored in legacy persisted backend-id fields.
    /// </summary>
    public ModelProviderId ProviderId { get; }

    /// <summary>
    /// Gets the user-facing runtime name.
    /// </summary>
    public string DisplayName { get; }

    /// <summary>Gets the store the sessions of this runtime are read from and written to.</summary>
    internal FileSystemAgentSessionStore SessionStore => Store;

    internal bool HasRetainedProviderWork => _options.Providers.Any(provider => provider.TurnExecutor is IAgentProviderRetainedWork { HasRetainedWork: true });

    internal Task WaitForProviderRetirementAsync()
        => Task.WhenAll(_options.Providers.Select(provider => provider.TurnExecutor).OfType<IAgentProviderRetainedWork>().Select(provider => provider.WaitForRetirementAsync()));

    private FileSystemAgentSessionStore Store
    {
        get
        {
            if (_store is not null)
            {
                return _store;
            }

            lock (_storeLock)
            {
                return _store ??= new FileSystemAgentSessionStore(
                    _layout,
                    _journalFile,
                    _options.SessionProjectionCache);
            }
        }
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_started)
        {
            return Task.CompletedTask;
        }

        cancellationToken.ThrowIfCancellationRequested();
        _started = true;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var registration in _options.Providers)
        {
            if (registration.TurnExecutor is IAgentProviderRetainedWork provider)
                await provider.ShutdownAsync().ConfigureAwait(false);
        }

        _started = false;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<AgentModelInfo>> ListModelsAsync(CancellationToken cancellationToken = default)
    {
        await StartAsync(cancellationToken).ConfigureAwait(false);

        var results = new List<AgentModelInfo>();
        foreach (var provider in _options.Providers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LogInfo(
                $"Listing models runtimeProviderId={ProviderId.Value} provider={provider.Provider.ProviderKey} displayName={provider.Provider.DisplayName} protocol={provider.Provider.ProtocolFamily} baseUri={FormatUri(provider.Provider.BaseUri)}");

            IReadOnlyList<AgentModelInfo> models;
            try
            {
                var modelCatalog = ResolveModelCatalog(provider);
                if (modelCatalog is null)
                {
                    continue;
                }

                models = await modelCatalog.ListModelsAsync(provider.Provider, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogWarn(
                    ex,
                    $"Failed to list models runtimeProviderId={ProviderId.Value} provider={provider.Provider.ProviderKey} displayName={provider.Provider.DisplayName} protocol={provider.Provider.ProtocolFamily} baseUri={FormatUri(provider.Provider.BaseUri)}");
                throw;
            }

            LogInfo(
                $"Listed models runtimeProviderId={ProviderId.Value} provider={provider.Provider.ProviderKey} displayName={provider.Provider.DisplayName} count={models.Count}");
            _modelCache[provider.Provider.ProviderKey] = models;
            results.AddRange(models);
        }

        var mergedModels = results
            .GroupBy(static model => model.Id, StringComparer.OrdinalIgnoreCase)
            .Select(static group => group.First())
            .OrderBy(static model => model.DisplayName ?? model.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        LogInfo($"Provider model catalog ready runtimeProviderId={ProviderId.Value} providers={_options.Providers.Count} models={mergedModels.Length}");
        return mergedModels;
    }

    /// <inheritdoc />
    public async Task<bool> DeleteSessionAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        await StartAsync(cancellationToken).ConfigureAwait(false);

        return await Store.DeleteSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IAgentSession> CreateSessionAsync(
        AgentSessionCreateOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        await StartAsync(cancellationToken).ConfigureAwait(false);

        var registration = ResolveProvider(options.ProviderKey);
        var now = DateTimeOffset.UtcNow;
        var sessionId = string.IsNullOrWhiteSpace(options.SessionId)
            ? Guid.CreateVersion7().ToString()
            : options.SessionId.Trim();
        var summary = new AgentSessionSummary
        {
            SessionId = sessionId,
            ProviderId = ProviderId,
            ProtocolFamily = registration.Provider.ProtocolFamily,
            ProviderKey = registration.Provider.ProviderKey,
            ModelId = options.Model,
            ReasoningEffort = options.ReasoningEffort,
            AgentPromptId = NormalizeOptionalText(options.AgentPromptId),
            WorkingDirectory = options.WorkingDirectory,
            WorktreeDirectory = options.LeaveWorktree ? null : NormalizeOptionalText(options.WorktreeDirectory),
            Title = NormalizeOptionalText(options.Title),
            TitleSource = options.TitleSource,
            Summary = null,
            ParentSessionId = NormalizeOptionalText(options.ParentSessionId),
            CreatedBySessionId = NormalizeOptionalText(options.CreatedBySessionId ?? options.ParentSessionId),
            NoParent = options.NoParent,
            CreatedByRunId = options.CreatedByRunId,
            CreatedAt = options.CreatedAt ?? now,
            UpdatedAt = now,
        };
        var state = new AgentSessionState
        {
            SessionId = sessionId,
            ProtocolFamily = registration.Provider.ProtocolFamily,
            ProviderKey = registration.Provider.ProviderKey,
            UpdatedAt = now,
        };

        await Store.UpsertSessionAsync(summary, cancellationToken).ConfigureAwait(false);
        await Store.UpsertStateAsync(state, cancellationToken).ConfigureAwait(false);
        return new AgentSession(
            ProviderId,
            registration.Provider,
            summary,
            state,
            [],
            Store,
            registration.TurnExecutor,
            options,
            allowProviderContinuation: true,
            cachedModels: GetCachedModels(registration), earlierHistory: null, secretMasker: _options.SecretMasker)
            { ModelCatalog = ResolveModelCatalog(registration), RequestGate = registration.RequestGate };
    }

    // Preparation is deliberately separate from legacy resume: no repair, cache upsert,
    // continuation mutation, provider execution, or externally usable session handle.
    internal async Task<AgentPreparedTransfer> PrepareTransferAsync(
        string sessionId, AgentSessionResumeOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = await Store.ReadTransferSnapshotAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (snapshot.Summary.NativeBinding is not null)
            throw new NotSupportedException("Native child views cannot change providers.");
        var provider = ResolveResumeProvider(options, snapshot.Summary);
        if (MatchesProvider(snapshot.Summary, provider.Provider))
            throw new InvalidOperationException("Provider transfer requires a different target provider.");
        var now = DateTimeOffset.UtcNow;
        var transferEventOffset = AgentSessionState.CountDurableEvents(snapshot.History);
        var state = snapshot.State.TransferToProvider(provider.Provider.ProviderKey, provider.Provider.ProtocolFamily, now, transferEventOffset);
        var summary = TransferSummaryToProvider(snapshot.Summary, options, state);
        cancellationToken.ThrowIfCancellationRequested();
        var candidate = new AgentSession(ProviderId, provider.Provider, summary, state, snapshot.History,
            Store, provider.TurnExecutor, options, allowProviderContinuation: false, cachedModels: GetCachedModels(provider),
            earlierHistory: null, attachProvider: false) { ModelCatalog = ResolveModelCatalog(provider), SecretMasker = _options.SecretMasker, RequestGate = provider.RequestGate };
        return new AgentPreparedTransfer(candidate, snapshot.Summary, snapshot.State, summary, state, snapshot.Revision);
    }

    /// <inheritdoc />
    public async Task<IAgentSession> ResumeSessionAsync(
        string sessionId,
        AgentSessionResumeOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(options);
        await StartAsync(cancellationToken).ConfigureAwait(false);

        var summary = await Store.GetSessionSummaryAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (summary is null)
        {
            throw new KeyNotFoundException($"The session '{sessionId}' was not found for runtime '{ProviderId.Value}'.");
        }

        if (summary.NativeBinding is { } native)
        {
            if (options.ProviderKey is { } requested && !string.Equals(requested, native.ProviderKey, StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException("Native child views cannot change providers.");
            if (!_providersByKey.TryGetValue(native.ProviderKey, out var original) || original.TurnExecutor is not IAgentProviderNativeSessions children
                || await NativeResumeRefusalAsync(options, cancellationToken).ConfigureAwait(false) is not null)
                return new JournalNativeSessionView(ProviderId, native, Store);

            var nativeState = await Store.GetStateAsync(sessionId, cancellationToken).ConfigureAwait(false)
                ?? new AgentSessionState { SessionId = sessionId, ProtocolFamily = summary.ProtocolFamily, ProviderKey = native.ProviderKey, UpdatedAt = DateTimeOffset.UtcNow };
            var nativeHistory = await Store.ReadEventsAsync(sessionId, cancellationToken).ConfigureAwait(false);
            return await children.ResumeNativeAsync(new(ProviderId, original.Provider, summary, nativeState, nativeHistory, Store, options)
                { SecretMasker = _options.SecretMasker }, native, cancellationToken).ConfigureAwait(false);
        }

        var provider = ResolveResumeProvider(options, summary);
        // A refused transfer must leave the old provider's continuation intact.
        if (provider.TurnExecutor is IAgentProviderRecovery &&
            await NativeResumeRefusalAsync(options, cancellationToken).ConfigureAwait(false) is { } refusal)
            throw new InvalidOperationException(refusal);

        var state = await Store.GetStateAsync(sessionId, cancellationToken).ConfigureAwait(false)
            ?? new AgentSessionState
            {
                SessionId = sessionId,
                ProtocolFamily = summary.ProtocolFamily,
                ProviderKey = summary.ProviderKey,
                UpdatedAt = summary.UpdatedAt,
            };
        // A summary of 1.8 that names the provider key as family is repaired: the provider continuation stays.
        if (MatchesProvider(state, provider.Provider) && AgentSessionProtocolFamily.IsKeyWrittenAsFamily(summary, state, provider.Provider.ProtocolFamily))
        {
            summary = summary with { ProtocolFamily = provider.Provider.ProtocolFamily };
            await Store.UpsertSessionAsync(summary, cancellationToken).ConfigureAwait(false);
        }

        var transferring = !MatchesProvider(summary, provider.Provider) || !MatchesProvider(state, provider.Provider);
        var readState = transferring ? state with { ProviderState = null } : state;
        var (history, earlier) = await ReadResumedHistoryAsync(sessionId, readState, provider, cancellationToken).ConfigureAwait(false);
        if (transferring)
        {
            var now = DateTimeOffset.UtcNow;
            var transferEventOffset = (earlier?.DurableEventCount ?? 0) + AgentSessionState.CountDurableEvents(history);
            state = state.TransferToProvider(provider.Provider.ProviderKey, provider.Provider.ProtocolFamily, now, transferEventOffset);
            summary = TransferSummaryToProvider(summary, options, state);
            await Store.UpsertSessionAsync(summary, cancellationToken).ConfigureAwait(false);
            await Store.UpsertStateAsync(state, cancellationToken).ConfigureAwait(false);
        }

        if (provider.TurnExecutor is IAgentProviderRecovery recovery)
        {
            // A fork or rewind continues with the history at the cut. Replaying a checkpoint from
            // the source would attach both sessions to its owner or bring back removed turns.
            if (state.ProviderBranch is not null)
            {
                state = state with { ProviderState = null, ProviderSessionId = null, ProviderBranch = null };
                await Store.UpsertStateAsync(state, cancellationToken).ConfigureAwait(false);
            }

            var context = new AgentProviderSessionContext(ProviderId, provider.Provider, OverrideSummary(summary, options), state, history, Store, options)
                { SecretMasker = _options.SecretMasker };
            var recovered = await recovery.RecoverAsync(context, cancellationToken).ConfigureAwait(false);
            state = recovered.State;
            history = recovered.History;
        }

        (summary, state) = await RepairRecoveredUsageAsync(summary, state, history, earlier, provider, options, cancellationToken).ConfigureAwait(false);

        return new AgentSession(
            ProviderId,
            provider.Provider,
            OverrideSummary(summary, options),
            state,
            history,
            Store,
            provider.TurnExecutor,
            options,
            allowProviderContinuation: false,
            cachedModels: GetCachedModels(provider),
            earlierHistory: earlier, secretMasker: _options.SecretMasker) { ModelCatalog = ResolveModelCatalog(provider), RequestGate = provider.RequestGate };
    }

    // Recovery can start an agent process before the first turn. Ask the same router a turn asks:
    // the host resolves its sandbox in RefuseRunAsync, so ProcessHost alone may still be unset.
    private static async ValueTask<string?> NativeResumeRefusalAsync(AgentSessionResumeOptions options, CancellationToken cancellationToken)
    {
        if (options.ProviderBoundary?.IsConfidential == true)
            return "A native agent cannot resume a confidential session.";
        if (options.ToolInterceptor?.IsReadOnly == true)
            return "A native agent cannot resume a read-only session.";
        if (options.BuiltInToolRouter is not { } router) return null;
        if (await router.RefuseRunAsync(true, cancellationToken).ConfigureAwait(false) is { } refusal)
            return refusal;
        return router.ProcessHost is null ? null : "A native agent cannot resume outside the session's sandbox.";
    }

    // What a session read again reads of its journal: what its provider needs, the rest when an action needs it.
    // - A provider that keeps the conversation and holds a state for it continues from that state: no event is read.
    // - A conversation CodeAlta sends starts at its last compaction checkpoint: the journal is read from there.
    // - Otherwise, or when the journal cannot be read that way, the whole history is read.
    private async Task<(IReadOnlyList<AgentEvent> History, AgentSessionEarlierHistory? Earlier)> ReadResumedHistoryAsync(
        string sessionId,
        AgentSessionState state,
        AgentRuntimeProviderRegistration provider,
        CancellationToken cancellationToken)
    {
        if (provider.TurnExecutor is IAgentProviderKeptConversation &&
            state.ProviderState is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } &&
            await Store.GetJournalStampAsync(sessionId, cancellationToken).ConfigureAwait(false) is { } noted)
        {
            // What this session appends from now on is in its own history: the events before are those of the journal as it is now.
            return ([], new AgentSessionEarlierHistory(
                token => Store.ReadEventsBeforeAsync(sessionId, noted, token), conversationIncluded: false, durableEventCount: null));
        }

        if (!string.IsNullOrWhiteSpace(state.CompactionCheckpointEventId))
        {
            AgentJournalTail? tail = null;
            try
            {
                tail = await Store.ReadEventsFromCheckpointAsync(sessionId, state.CompactionCheckpointEventId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                // A journal the bounded reader does not take (a format, a record too large) is read whole.
            }

            if (tail is not null)
            {
                var start = tail.StartOffset;
                return (tail.Events, new AgentSessionEarlierHistory(
                    token => Store.ReadEventsBeforeAsync(sessionId, start, token),
                    conversationIncluded: true,
                    durableEventCount: state.CompactionEventOffset is > 0 and var offset ? offset - 1 : null));
            }
        }

        return (await Store.ReadEventsAsync(sessionId, cancellationToken).ConfigureAwait(false), null);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        foreach (var registration in _options.Providers)
        {
            switch (registration.TurnExecutor)
            {
                case IAsyncDisposable asyncDisposable:
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                    break;
                case IDisposable disposable:
                    disposable.Dispose();
                    break;
            }
        }
    }

    internal bool HasNativeOwner(string ownerId) => _options.Providers.Any(provider => provider.TurnExecutor is IAgentProviderNativeSessions native && native.OwnsOwner(ownerId));
    internal bool HasNativeStateOwner(AgentSessionState state)
        => state.ProviderBranch is null && _options.Providers.Any(provider => provider.Provider.ProviderKey == state.ProviderKey
            && provider.TurnExecutor is IAgentProviderNativeSessions native && native.OwnsStateOwner(state));

    private AgentRuntimeProviderRegistration ResolveProvider(string? providerKey)
    {
        if (!string.IsNullOrWhiteSpace(providerKey))
        {
            if (_providersByKey.TryGetValue(providerKey.Trim(), out var resolved))
            {
                return resolved;
            }

            throw new KeyNotFoundException($"The provider '{providerKey}' is not registered for provider runtime '{ProviderId.Value}'.");
        }

        var preferred = _options.Providers.FirstOrDefault(static provider => provider.Provider.IsDefault)
            ?? (_options.Providers.Count == 1 ? _options.Providers[0] : null);
        if (preferred is null)
        {
            throw new InvalidOperationException(
                $"Provider runtime '{ProviderId.Value}' requires an explicit provider key because no single default provider is configured.");
        }

        return preferred;
    }

    private AgentRuntimeProviderRegistration ResolveResumeProvider(
        AgentSessionResumeOptions options,
        AgentSessionSummary summary)
    {
        if (!string.IsNullOrWhiteSpace(options.ProviderKey))
        {
            return ResolveProvider(options.ProviderKey);
        }

        if (!string.IsNullOrWhiteSpace(summary.ProviderKey) &&
            _providersByKey.TryGetValue(summary.ProviderKey, out var lastProvider))
        {
            return lastProvider;
        }

        return ResolveProvider(null);
    }

    private AgentSessionSummary TransferSummaryToProvider(
        AgentSessionSummary summary,
        AgentSessionResumeOptions options,
        AgentSessionState state)
        => summary.TransferToProvider(ProviderId, state, NormalizeOptionalText(options.Model), options.ReasoningEffort) with
        {
            AgentPromptId = NormalizeOptionalText(options.AgentPromptId) ?? summary.AgentPromptId,
            WorkingDirectory = string.IsNullOrWhiteSpace(options.WorkingDirectory) ? summary.WorkingDirectory : options.WorkingDirectory,
            WorktreeDirectory = ResumedWorktree(summary, options),
            Title = string.IsNullOrWhiteSpace(options.Title) ? summary.Title : options.Title.Trim(),
            TitleSource = summary.TitleSource ?? options.TitleSource,
        };

    private static AgentSessionSummary OverrideSummary(
        AgentSessionSummary summary,
        AgentSessionResumeOptions options)
    {
        return summary with
        {
            ModelId = string.IsNullOrWhiteSpace(options.Model) ? summary.ModelId : options.Model,
            ReasoningEffort = options.ReasoningEffort ?? summary.ReasoningEffort,
            AgentPromptId = NormalizeOptionalText(options.AgentPromptId) ?? summary.AgentPromptId,
            WorkingDirectory = string.IsNullOrWhiteSpace(options.WorkingDirectory) ? summary.WorkingDirectory : options.WorkingDirectory,
            WorktreeDirectory = ResumedWorktree(summary, options),
            Title = string.IsNullOrWhiteSpace(options.Title) ? summary.Title : options.Title.Trim(),
            // A session written before sources were recorded is given the one its host decided on; any other keeps its own.
            TitleSource = summary.TitleSource ?? options.TitleSource,
        };
    }

    // A resume that names no worktree keeps the one the session has: only leaving it takes the session out of it.
    private static string? ResumedWorktree(AgentSessionSummary summary, AgentSessionResumeOptions options)
        => options.LeaveWorktree ? null : NormalizeOptionalText(options.WorktreeDirectory) ?? summary.WorktreeDirectory;

    private static string? NormalizeOptionalText(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private async Task<(AgentSessionSummary Summary, AgentSessionState State)> RepairRecoveredUsageAsync(
        AgentSessionSummary summary,
        AgentSessionState state,
        IReadOnlyList<AgentEvent> history,
        AgentSessionEarlierHistory? earlier,
        AgentRuntimeProviderRegistration provider,
        AgentSessionResumeOptions options,
        CancellationToken cancellationToken)
    {
        var originalSummaryUsage = summary.Usage;
        var originalStateUsage = state.Usage;
        var skipDurableEvents = state.ProviderTransferEventOffset is > 0 and var transferOffset
            ? Math.Max(0, transferOffset - (earlier?.DurableEventCount ?? 0))
            : 0;
        var recoveredUsage = AgentUsageFactory.RecoverUsageFromHistory(history, skipDurableEvents);
        if (ShouldPreferRecoveredUsage(recoveredUsage, summary.Usage))
        {
            summary = summary with { Usage = recoveredUsage };
        }

        if (ShouldPreferRecoveredUsage(recoveredUsage, state.Usage))
        {
            state = state with { Usage = recoveredUsage };
        }

        var effectiveModelId = options.Model ??
                               summary.ModelId ??
                               state.Usage?.LastOperation?.Model ??
                               summary.Usage?.LastOperation?.Model;
        if (!string.IsNullOrWhiteSpace(effectiveModelId))
        {
            try
            {
                var models = GetCachedModels(provider);
                if (models.Count > 0)
                {
                    var modelInfo = AgentModelIdentity.FindBestMatch(models, effectiveModelId);
                    if (modelInfo is not null)
                    {
                        summary = summary with { Usage = AgentUsageFactory.AttachModelInfo(summary.Usage, modelInfo) };
                        state = state with { Usage = AgentUsageFactory.AttachModelInfo(state.Usage, modelInfo) };
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
            }
        }

        var summaryChanged = !Equals(summary.Usage, originalSummaryUsage);
        var stateChanged = !Equals(state.Usage, originalStateUsage);
        if (summaryChanged)
        {
            await Store.UpsertSessionAsync(summary, cancellationToken).ConfigureAwait(false);
        }

        if (stateChanged)
        {
            await Store.UpsertStateAsync(state, cancellationToken).ConfigureAwait(false);
        }

        return (summary, state);
    }

    private static bool ShouldPreferRecoveredUsage(AgentSessionUsage? recovered, AgentSessionUsage? current)
    {
        if (recovered is null)
        {
            return false;
        }

        if (current is null)
        {
            return true;
        }

        if (recovered.UpdatedAt != default && current.UpdatedAt != default)
        {
            if (recovered.UpdatedAt > current.UpdatedAt)
            {
                return true;
            }

            if (recovered.UpdatedAt < current.UpdatedAt)
            {
                return false;
            }
        }

        return (current.Window is null && recovered.Window is not null) ||
               (current.LastOperation is null && recovered.LastOperation is not null) ||
               (current.RateLimits is null && recovered.RateLimits is not null) ||
               (current.CurrentTokens is null && recovered.CurrentTokens is not null) ||
               (current.TokenLimit is null && recovered.TokenLimit is not null);
    }

    private IReadOnlyList<AgentModelInfo> GetCachedModels(AgentRuntimeProviderRegistration provider)
    {
        var providerKey = provider.Provider.ProviderKey;
        var state = _options.ModelProviderInitializationService?.CurrentStates.FirstOrDefault(
            state => string.Equals(state.ProviderId.Value, providerKey, StringComparison.OrdinalIgnoreCase));
        if (state?.Models is { Count: > 0 } models)
        {
            _modelCache[providerKey] = models;
            return models;
        }

        return _modelCache.TryGetValue(providerKey, out var cached) ? cached : [];
    }

    private static IModelProviderModelCatalog? ResolveModelCatalog(AgentRuntimeProviderRegistration provider)
        => provider.ModelCatalog ?? provider.TurnExecutor as IModelProviderModelCatalog;

    private static bool MatchesProvider(AgentSessionSummary summary, ModelProviderRuntimeDescriptor provider)
        => string.Equals(summary.ProtocolFamily, provider.ProtocolFamily, StringComparison.OrdinalIgnoreCase) &&
           string.Equals(summary.ProviderKey, provider.ProviderKey, StringComparison.OrdinalIgnoreCase);

    private static bool MatchesProvider(AgentSessionState state, ModelProviderRuntimeDescriptor provider)
        => string.Equals(state.ProtocolFamily, provider.ProtocolFamily, StringComparison.OrdinalIgnoreCase) &&
           string.Equals(state.ProviderKey, provider.ProviderKey, StringComparison.OrdinalIgnoreCase);

    private static string FormatUri(Uri? uri)
        => uri?.ToString() ?? "<default>";

    private static void LogInfo(string message)
    {
        Logger.Info(message);
    }

    private static void LogWarn(Exception exception, string message)
    {
        Logger.Warn(exception, message);
    }
}
