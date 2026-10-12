using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;

namespace CodeAlta.Orchestration.Runtime;

public sealed partial class AgentHub
{
    private readonly ISessionRetentionAdmission? _retentionAdmission;
    private readonly List<Exception> _retainedPreparations = [];
    private int _preparations;
    private TaskCompletionSource? _preparationsIdle;

    private static async Task<T> InvokeOriginalAsync<T>(Func<Task<T>> invoke)
    {
        Task<T>? result = null;
        await InvokeOriginalAsync(() => (Task)(result = invoke())).ConfigureAwait(false);
        return result!.GetAwaiter().GetResult();
    }

    private static async Task InvokeOriginalAsync(Func<Task> invoke)
    {
        var original = new OwnedSessionCommandService.OriginalInvocation();
        original.Launch(invoke);
        if (await original.Outcome.ConfigureAwait(false) is not { } failure) return;
        // Await alone unwraps a multiply-faulted task to its first exception. The invocation keeps
        // the complete original aggregate, including sibling retention signals and their owners.
        if (OwnedProviderEventForwarding.HasRetention(failure))
            throw new AgentDependencyRetentionException("hub", "original operation", [failure], original);
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
    }

    private static async Task<T> ExecuteReferencedAsync<T>(SessionEntry entry, Func<Task<T>> invoke)
    {
        var original = entry.Lifetime.RecordRun(() => invoke());
        try
        {
            original.Launch();
            if (await original.Outcome.ConfigureAwait(false) is { } failure)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
            return ((Task<T>)original.Original!).GetAwaiter().GetResult();
        }
        finally { entry.Lifetime.CompleteReference(original.Failure, original); }
    }

    private async Task<AgentSessionHandle> PrepareSessionAsync(AgentSessionCreateOptions options,
        string? resumeId, CancellationToken cancellationToken)
    {
        var providerId = ResolveProviderId(options);
        lock (_disposalGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_preparations++ == 0) _preparationsIdle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        var protection = new PreparationProtection(_retentionAdmission);
        ProviderSessionRuntimeLease? runtime = null;
        IAgentSession? session = null;
        SessionEntry? entry = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            // No provider factory, Start, Create, Resume, or callback registration precedes this claim.
            protection.Acquire(resumeId ?? options.SessionId, options.ParentSessionId, options.CreatedBySessionId);
            AgentNativeSessionBinding? native = null;
            if (resumeId is not null)
            {
                // Admission precedes every native journal read and provider lookup, including fallback views.
                var store = _stateRootPath is null ? null : new FileSystemAgentSessionStore(new(_stateRootPath), _journalFile, _sessionProjectionCache);
                var summary = store is null ? null : await store.GetSessionSummaryAsync(resumeId, cancellationToken).ConfigureAwait(false);
                if (_retentionAdmission is not null && summary is null)
                    throw new KeyNotFoundException($"The session '{resumeId}' no longer has an owned journal.");
                native = summary?.NativeBinding;
                var state = store is null ? null : await store.GetStateAsync(resumeId, cancellationToken).ConfigureAwait(false);
                providerId = native is null ? providerId : new ModelProviderId(native.ProviderKey);
                if (native is not null)
                {
                    protection.Acquire(native.RootSessionId, native.ParentSessionId, null);
                    if (options.ProviderKey is { } requested && requested != native.ProviderKey)
                        throw new NotSupportedException("Native child views cannot change providers.");
                }
                if (native is not null || state?.ProviderKey == providerId.Value)
                {
                    await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        var existing = _sessions.Values.FirstOrDefault(candidate => candidate.SessionId == resumeId && !candidate.Lifetime.DependenciesReleased &&
                            (native is not null || state is not null && candidate.Runtime.OwnsStateOwner(state)));
                        if (existing is not null) { protection.Dispose(); return existing.Handle; }
                        lock (_disposalGate)
                            runtime = _sessions.Values.Select(candidate => candidate.Runtime).Concat(_retiredRuntimes.Keys).Distinct()
                                .FirstOrDefault(candidate => (native is not null ? candidate.OwnsOwner(native.RootOwnerId) : state is not null && candidate.OwnsStateOwner(state)) && candidate.TryAddReference());
                    }
                    finally { _gate.Release(); }
                    if (native is not null && runtime is null && !_modelProviderRegistry.ListProviders().Any(provider => provider.ProviderId.Value == native.ProviderKey && provider.ProviderType == summary!.ProtocolFamily))
                    {
                        runtime = new ProviderSessionRuntimeLease();
                        session = new JournalNativeSessionView(providerId, native, store!);
                    }
                }
            }
            runtime ??= await InvokeOriginalAsync(() => CreateStartedProviderRuntimeAsync(providerId, cancellationToken)).ConfigureAwait(false);
            runtime.RetainProtection(protection);
            session ??= resumeId is null
                ? await InvokeOriginalAsync(() => runtime.CreateSessionAsync(WithNativeHost(options, providerId, runtime), cancellationToken)).ConfigureAwait(false)
                : await InvokeOriginalAsync(() => runtime.ResumeSessionAsync(resumeId, (AgentSessionResumeOptions)WithNativeHost(options, providerId, runtime), cancellationToken)).ConfigureAwait(false);
            EnsureRuntimePreservedRequestedSessionId(resumeId ?? options.SessionId, session.SessionId);
            protection.Narrow(session.SessionId);
            // Cold native recovery can attach the child through the host before Resume returns.
            if (native is not null)
            {
                await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    var attached = _sessions.Values.FirstOrDefault(candidate => candidate.SessionId == resumeId && !candidate.Lifetime.DependenciesReleased);
                    if (attached is not null) { runtime.ReleaseReference(); return attached.Handle; }
                }
                finally { _gate.Release(); }
            }
            entry = new SessionEntry(new AgentSessionCoordinator(session), runtime, RetireProviderRuntimeAsync);
            return await AttachSessionAsync(providerId, entry, session, native?.ParentSessionId ?? options.ParentSessionId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            try
            {
                if (OwnedProviderEventForwarding.HasRetention(failure))
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
                if (entry is not null)
                    await InvokeOriginalAsync(() => entry.DisposeAsync().AsTask()).ConfigureAwait(false);
                else
                {
                    if (session is not null) await InvokeOriginalAsync(() => session.DisposeAsync().AsTask()).ConfigureAwait(false);
                    if (runtime is not null) await InvokeOriginalAsync(() => RetireProviderRuntimeAsync(runtime).AsTask()).ConfigureAwait(false);
                    else protection.Dispose();
                }
            }
            catch (Exception cleanupFailure)
            {
                // An uncertain original/disposal is not permission to retire its journal. Keep the
                // lease and dependency graph, including failures before an entry could be published.
                var retained = new AgentDependencyRetentionException("hub", "preparation cleanup",
                    [failure, cleanupFailure], new { protection, runtime, session, entry });
                lock (_disposalGate) _retainedPreparations.Add(retained);
                throw retained;
            }
            throw;
        }
        finally
        {
            lock (_disposalGate)
                if (--_preparations == 0) _preparationsIdle!.TrySetResult();
        }
    }

    // Preparation transfers claims to the original runtime before provider work. Native descendants
    // and retained background work keep them until physical runtime cleanup completes.
    private sealed class PreparationProtection(ISessionRetentionAdmission? admission) : IDisposable
    {
        private readonly List<IDisposable> _claims = [];
        private IDisposable? _unscoped;
        private string? _sessionId;

        internal void Acquire(string? sessionId, string? parentId, string? createdById)
        {
            if (admission is null) return;
            _sessionId = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId.Trim();
            if (_sessionId is null)
                _unscoped = admission.TryProtectAll() ?? throw Refused();
            else
                Protect(_sessionId);
            if (!string.IsNullOrWhiteSpace(parentId)) Protect(parentId.Trim());
            if (!string.IsNullOrWhiteSpace(createdById)) Protect(createdById.Trim());
        }

        internal void Narrow(string actualId)
        {
            if (admission is null) return;
            ArgumentException.ThrowIfNullOrWhiteSpace(actualId);
            if (!string.Equals(actualId, actualId.Trim(), StringComparison.Ordinal))
                throw new InvalidOperationException("A provider returned a noncanonical session identity.");
            if (_sessionId is null) Protect(actualId);
            // Acquire the narrower claim before releasing all-session protection.
            Interlocked.Exchange(ref _unscoped, null)?.Dispose();
        }

        private void Protect(string id) => _claims.Add(admission!.TryProtectSession(id) ?? throw Refused());
        private static InvalidOperationException Refused() => new("Automatic retirement already owns the requested session.");

        public void Dispose()
        {
            foreach (var claim in _claims) claim.Dispose();
            _claims.Clear();
            Interlocked.Exchange(ref _unscoped, null)?.Dispose();
        }
    }
}
