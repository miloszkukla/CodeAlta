using System.Collections.Concurrent;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;

namespace CodeAlta.Orchestration.Runtime;

public sealed partial class SessionRuntimeService
{
    // Null loads prepare a passive attachment. An empty list is the first actual native turn.
    internal Func<AgentNativeSessionBinding, SessionViewDescriptor, ProjectDescriptor?, IReadOnlyList<string>?, CancellationToken, Task<IReadOnlyList<AgentToolDefinition>>>? NativeTools { get; set; }
    private readonly CodeAlta.Core.IO.FilePathLocks _nativeHistoryLocks = new();
    private readonly ConcurrentDictionary<(string Session, string Run), SessionPermissionService.OwnedPermissionExecution> _nativePermissions = new();

    private AgentNativeChildHost CreateNativeChildHost() => new()
    {
        PrepareAsync = async (binding, token) => (await PrepareNativeChildAsync(binding, token).ConfigureAwait(false)).Options,
        AttachedAsync = AttachNativeChildAsync,
        PrepareTurnAsync = async (binding, run, token) =>
        {
            var (root, project) = await RequireNativeChildContextAsync(binding, token).ConfigureAwait(false);
            if (!_entries.TryGetValue(binding.SessionId, out var entry) || entry.NativeBinding != binding || entry.Attachment.IsRetiring)
                throw new InvalidOperationException("The original native child attachment is unavailable.");
            // The child shares Codex's process, but its host tools and plugin grants belong to this session and turn.
            var session = entry.ToDescriptor();
            InheritToolPatterns(binding.SessionId, binding.ParentSessionId, binding.RootSessionId);
            await RequireHostToolPatternsAsync(session, token).ConfigureAwait(false);
            var disabled = _instructionTemplateProvider.ResolveDisabledTools(session, project, session.AgentPromptId);
            var hookScope = await CreateHookScopeAsync(session, project, binding.WorkingDirectory, token).ConfigureAwait(false);
            var interceptor = CreateToolInterceptor(hookScope);
            var permission = await Permissions.CreateOwnedExecutionAsync(Guid.NewGuid(), binding.SessionId, token, GetPermissionPolicy(binding.SessionId), enableUserInput: true).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Native child interaction admission is closed.");
            try
            {
                if (!await Permissions.BindOwnedExecutionAsync(permission, _runtimeInstanceId, entry.Attachment, entry.ProviderId).ConfigureAwait(false) ||
                    !await Permissions.BindOwnedRunAsync(permission, run, token).ConfigureAwait(false) || !_nativePermissions.TryAdd((binding.SessionId, run.Value), permission))
                    throw new InvalidOperationException("The native child turn could not bind its interaction owner.");
                return new AgentSessionCreateOptions
                {
                    SessionId = binding.SessionId, ParentSessionId = binding.ParentSessionId, ProviderKey = binding.ProviderKey,
                    WorkingDirectory = binding.WorkingDirectory, ProjectRoots = project is null ? [] : [project.ProjectPath], Model = session.ModelId,
                    PrepareNativeToolsAsync = NativeTools is { } prepare ? (loaded, ct) => prepare(binding, root, project, loaded, ct) : null,
                    DisabledBuiltInTools = disabled, DisabledToolPatterns = GetDisabledToolPatterns(binding.SessionId),
                    ToolInterceptor = interceptor,
                    CreatePluginToolWrapperAsync = ToolPlugins is { } plugins
                        ? (id, ct) => plugins.CreatePluginToolWrapperAsync(hookScope with { SessionId = id }, entry.ProviderId, session.ModelId, ct)
                        : null,
                    OnPermissionRequest = Permissions.CreateOwnedCommandHandler(permission), OnUserInputRequest = Permissions.CreateOwnedUserInputHandler(permission),
                };
            }
            catch { await Permissions.CloseOwnedExecutionAsync(permission).ConfigureAwait(false); throw; }
        },
        TurnClosedAsync = async (binding, run) =>
        {
            if (_nativePermissions.TryGetValue((binding.SessionId, run.Value), out var permission))
            {
                await Permissions.CloseOwnedExecutionAsync(permission).ConfigureAwait(false);
                _nativePermissions.TryRemove((binding.SessionId, run.Value), out _);
            }
        },
    };

    // A native child shares the original process. Recover its history without starting that process when
    // the root is no longer available, or its current policy would forbid a live attachment.
    private async Task<bool> CanAttachNativeChildAsync(SessionViewDescriptor? root, AgentNativeSessionBinding binding, CancellationToken token)
    {
        if (root is null || root.ResolvedProviderKey != binding.ProviderKey || root.Status == SessionViewStatus.Archived || root.SideForkOpened is not null
            || !AgentSessionOptions.Of(root.Options).SubSessions || _projectCatalog.IsReadOnly
            || RefuseIfHeldElsewhere(binding.SessionId) is not null || RefuseIfHeldElsewhere(binding.RootSessionId) is not null
            || (binding.RootWorkingDirectory is { } directory && !string.Equals(root.WorkingDirectory, directory, StringComparison.Ordinal))
            || !IsProviderInSpace(binding.ProviderKey, await ResolveSpaceIdAsync(root.SpaceId, root.ProjectRef, token).ConfigureAwait(false))
            || await IsConfidentialAsync(root, token).ConfigureAwait(false))
            return false;
        var sandbox = await ResolveSandboxAsync(root.Sandbox, binding.ProviderKey, root.ModelId, root.ProjectRef, root.SpaceId, token).ConfigureAwait(false);
        return !sandbox.IsSandboxed;
    }

    private async Task<(SessionViewDescriptor Root, ProjectDescriptor? Project)> RequireNativeChildContextAsync(
        AgentNativeSessionBinding binding, CancellationToken token)
    {
        if (binding.ParentTurnId is null) throw new InvalidOperationException("The native spawning turn is unproven.");
        var parent = await ResolveParentFromCachedStoreAsync(binding.RootSessionId, token).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The original root's catalog context is missing.");
        if (!await CanAttachNativeChildAsync(parent, binding, token).ConfigureAwait(false))
            throw new NotSupportedException("The original session does not allow running a native child.");
        var projects = await _projectCatalog.LoadAsync(token).ConfigureAwait(false);
        var project = projects.SingleOrDefault(item => item.Id == parent.ProjectRef);
        if (parent.ProjectRef is not null && project is not { Archived: false })
            throw new InvalidOperationException("The original native session's project is unavailable.");
        return (parent, project);
    }

    private async Task<(SessionViewDescriptor Root, AgentSessionCreateOptions Options)> PrepareNativeChildAsync(
        AgentNativeSessionBinding binding, CancellationToken token)
    {
        var (parent, project) = await RequireNativeChildContextAsync(binding, token).ConfigureAwait(false);
        return (parent, new AgentSessionCreateOptions
        {
            SessionId = binding.SessionId, ParentSessionId = binding.ParentSessionId, ProviderKey = binding.ProviderKey, WorkingDirectory = binding.WorkingDirectory,
            ProjectRoots = project is null ? [] : [project.ProjectPath], Tools = NativeTools is { } prepare ? await prepare(binding, parent, project, null, token).ConfigureAwait(false) : [],
            OnPermissionRequest = Permissions.OwnedDefaultPermissionHandler, OnUserInputRequest = Permissions.OwnedDefaultUserInputHandler,
        });
    }

    private async Task AttachNativeChildAsync(IAgentSession view, AgentSessionSummary summary, CancellationToken token)
    {
        var binding = summary.NativeBinding ?? throw new InvalidOperationException("The native view has no durable binding.");
        var (parent, options) = await PrepareNativeChildAsync(binding, token).ConfigureAwait(false);
        var handle = await _agentHub.GetNativeHandleAsync(binding.SessionId, token).ConfigureAwait(false);
        var descriptor = new SessionViewDescriptor
        {
            SessionId = binding.SessionId, Kind = parent.Kind, ProjectRef = parent.ProjectRef, ProviderId = binding.ProviderKey, ProviderKey = binding.ProviderKey,
            NativeBinding = binding, ParentSessionId = binding.ParentSessionId, WorkingDirectory = binding.WorkingDirectory,
            SpaceId = parent.SpaceId, Options = parent.Options, PermissionMode = parent.PermissionMode,
            ModelId = summary.ModelId, ReasoningEffort = summary.ReasoningEffort,
            Title = summary.Title ?? "Codex native child", Status = SessionViewStatus.Active, CreatedAt = summary.CreatedAt, UpdatedAt = summary.UpdatedAt,
            LastActiveAt = summary.UpdatedAt, StartedAt = summary.CreatedAt, AgentPromptId = parent.AgentPromptId,
        };
        await AttachNativeViewAsync(descriptor, handle, view, options, token).ConfigureAwait(false);
    }

    private async Task<RuntimeSessionEntry> AttachNativeViewAsync(SessionViewDescriptor session, AgentSessionHandle handle,
        IAgentSession? view, AgentSessionCreateOptions? options, CancellationToken token)
    {
        var id = session.SessionId;
        var attachment = _forwarding.RegisterAttachment(id, handle.HandleId.ToString(), () => Task.CompletedTask,
            () => _agentHub.StopSessionAsync(handle.HandleId, CancellationToken.None));
        attachment.CloseOwnedPermissions = () => Permissions.InvalidateOwnedAttachmentAsync(attachment);
        try
        {
            var actor = GetActorForWork(id);
            if (view is not null)
            {
                ClaimEntryLease(id);
                await actor.QueryAsync(async ct =>
                {
                    await UpdateSessionLocalStateAsync(session, ct, session.PermissionMode, createdOptions: session.Options).ConfigureAwait(false);
                    return true;
                }, token).ConfigureAwait(false);
                await _agentSessionCatalog.NotifySessionCreatedAsync(id, token).ConfigureAwait(false);
            }
            RuntimeSessionEntry? entry = null;
            var projector = new EventProjector(id, item => _events.TryPublish(item), item => entry?.ObserveEvent(item));
            entry = new RuntimeSessionEntry(id, handle.HandleId, session.Kind, session.Status, handle.ProviderId, session.ResolvedProviderKey,
                session.ProjectRef, session.ParentSessionId, session.CreatedBy, session.CreatedAt, session.Title, session.WorkingDirectory, session.ModelId, session.ReasoningEffort,
                session.AgentPromptId, null, null, options?.ProjectRoots ?? [], options?.Tools ?? [], CreateToolSignatures(options?.Tools),
                Permissions.OwnedDefaultPermissionHandler, Permissions.OwnedDefaultUserInputHandler, null, projector, attachment)
            {
                NativeBinding = session.NativeBinding,
                SpaceId = session.SpaceId,
                Options = AgentSessionOptions.Of(session.Options),
                PermissionMode = session.PermissionMode,
                ProviderRegistrationVersion = _agentHub.GetProviderRegistrationVersion(session.ResolvedProviderKey),
            };
            projector.Entry = entry;
            void Observe(AgentEvent item) => _ = PostAgentEventToActorAsync(actor, id, projector, item, entry.ActivityOpen);
            attachment.InstallSubscription(view is null
                ? await _agentHub.SubscribeSessionEventsAsync(handle.HandleId, Observe, token).ConfigureAwait(false)
                : view.Subscribe(Observe));
            attachment.CompleteSetup();
            await actor.QueryAsync(_ =>
            {
                ObjectDisposedException.ThrowIf(_forwarding.IsClosed || attachment.IsRetiring, this);
                if (_entries.TryGetValue(id, out var current) && !current.Attachment.IsRetiring)
                    throw new InvalidOperationException("The native child already has an active host attachment.");
                if (view is not null) ClaimEntryLease(id);
                _entries[id] = entry;
                if (view is not null) entry.OpenActivity();
                return ValueTask.FromResult(true);
            }, token).ConfigureAwait(false);
            if (view is not null)
            {
                PublishSessionCatalogEvent(session);
                PublishSessionLifecycleEvent(id);
            }
            return entry;
        }
        catch (Exception failure)
        {
            // Retirement joins setup, even when a journal write or event subscription failed.
            attachment.CompleteSetup();
            try { await _forwarding.RetireAsync(attachment).ConfigureAwait(false); }
            catch (Exception cleanupFailure) { throw new AggregateException(failure, cleanupFailure); }
            finally { if (view is not null) ReleaseEntryLeaseWithoutEntry(id); }
            throw;
        }
    }

    private static void RejectNativeInput(SessionViewDescriptor session)
    {
        if (session.NativeBinding is not null) throw new NotSupportedException("Native child views support history, status and targeted stop; send input through their native parent.");
    }
}
