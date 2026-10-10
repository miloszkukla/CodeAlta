using System.Collections.Concurrent;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;

namespace CodeAlta.Orchestration.Runtime;

public sealed partial class SessionRuntimeService
{
    internal Func<AgentNativeSessionBinding, ProjectDescriptor?, CancellationToken, Task<IReadOnlyList<AgentToolDefinition>>>? NativeTools { get; set; }
    private readonly ConcurrentDictionary<(string Session, string Run), SessionPermissionService.OwnedPermissionExecution> _nativePermissions = new();

    private AgentNativeChildHost CreateNativeChildHost() => new()
    {
        PrepareAsync = PrepareNativeChildAsync,
        AttachedAsync = AttachNativeChildAsync,
        PrepareTurnAsync = async (binding, run, token) =>
        {
            var prepared = await PrepareNativeChildAsync(binding, token).ConfigureAwait(false);
            if (!_entries.TryGetValue(binding.SessionId, out var entry) || entry.NativeBinding != binding || entry.Attachment.IsRetiring)
                throw new InvalidOperationException("The original native child attachment is unavailable.");
            var permission = await Permissions.CreateOwnedExecutionAsync(Guid.NewGuid(), binding.SessionId, token, GetPermissionPolicy(binding.SessionId), enableUserInput: true).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Native child interaction admission is closed.");
            try
            {
                if (!await Permissions.BindOwnedExecutionAsync(permission, _runtimeInstanceId, entry.Attachment, entry.ProviderId).ConfigureAwait(false) ||
                    !await Permissions.BindOwnedRunAsync(permission, run, token).ConfigureAwait(false) || !_nativePermissions.TryAdd((binding.SessionId, run.Value), permission))
                    throw new InvalidOperationException("The native child turn could not bind its interaction owner.");
                return new AgentSessionCreateOptions
                {
                    SessionId = binding.SessionId, ProviderKey = binding.ProviderKey, WorkingDirectory = binding.WorkingDirectory, Tools = prepared.Tools,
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

    private async Task<AgentSessionCreateOptions> PrepareNativeChildAsync(AgentNativeSessionBinding binding, CancellationToken token)
    {
        if (binding.ParentTurnId is null) throw new InvalidOperationException("The native spawning turn is unproven.");
        var parent = await ResolveParentFromCachedStoreAsync(binding.RootSessionId, token).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The original root's catalog context is missing.");
        var projects = await _projectCatalog.LoadAsync(token).ConfigureAwait(false);
        var project = projects.SingleOrDefault(item => item.Id == parent.ProjectRef);
        return new AgentSessionCreateOptions
        {
            SessionId = binding.SessionId, ParentSessionId = binding.ParentSessionId, ProviderKey = binding.ProviderKey, WorkingDirectory = binding.WorkingDirectory,
            ProjectRoots = project is null ? [] : [project.ProjectPath], Tools = NativeTools is { } prepare ? await prepare(binding, project, token).ConfigureAwait(false) : [],
            OnPermissionRequest = Permissions.OwnedDefaultPermissionHandler, OnUserInputRequest = Permissions.OwnedDefaultUserInputHandler,
        };
    }

    private async Task AttachNativeChildAsync(IAgentSession view, AgentSessionSummary summary, CancellationToken token)
    {
        var binding = summary.NativeBinding ?? throw new InvalidOperationException("The native view has no durable binding.");
        var parent = await ResolveParentFromCachedStoreAsync(binding.RootSessionId, token).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The original root's catalog context is missing.");
        var handle = await _agentHub.GetNativeHandleAsync(binding.SessionId, token).ConfigureAwait(false);
        var options = await PrepareNativeChildAsync(binding, token).ConfigureAwait(false);
        var descriptor = new SessionViewDescriptor
        {
            SessionId = binding.SessionId, Kind = parent.Kind, ProjectRef = parent.ProjectRef, ProviderId = binding.ProviderKey, ProviderKey = binding.ProviderKey,
            NativeBinding = binding, ParentSessionId = binding.ParentSessionId, WorkingDirectory = binding.WorkingDirectory,
            Title = summary.Title ?? "Codex native child", Status = SessionViewStatus.Active, CreatedAt = summary.CreatedAt, UpdatedAt = summary.UpdatedAt,
            LastActiveAt = summary.UpdatedAt, StartedAt = summary.CreatedAt, AgentPromptId = parent.AgentPromptId,
        };
        var attachment = _forwarding.RegisterAttachment(binding.SessionId, handle.HandleId.ToString(),
            () => Task.CompletedTask, () => _agentHub.StopSessionAsync(handle.HandleId, CancellationToken.None));
        attachment.CloseOwnedPermissions = () => CloseOwnedQueueAttachmentAsync(attachment);
        var actor = GetActorForWork(binding.SessionId);
        RuntimeSessionEntry? entry = null;
        var projector = new EventProjector(binding.SessionId, item => _events.TryPublish(item), item => entry?.ObserveEvent(item));
        entry = new RuntimeSessionEntry(binding.SessionId, handle.HandleId, descriptor.Kind, descriptor.Status, summary.ProviderId, binding.ProviderKey,
            descriptor.ProjectRef, binding.ParentSessionId, null, summary.CreatedAt, descriptor.Title, binding.WorkingDirectory, summary.ModelId, summary.ReasoningEffort,
            descriptor.AgentPromptId, null, null, options.ProjectRoots, options.Tools, CreateToolSignatures(options.Tools), options.OnPermissionRequest,
            options.OnUserInputRequest, null, projector, attachment) { NativeBinding = binding, ProviderRegistrationVersion = _agentHub.GetProviderRegistrationVersion(binding.ProviderKey) };
        projector.Entry = entry;
        try
        {
            await UpdateSessionLocalStateAsync(descriptor, token).ConfigureAwait(false);
            var subscription = view.Subscribe(item => _ = PostAgentEventToActorAsync(actor, binding.SessionId, projector, item, entry.ActivityOpen));
            attachment.InstallSubscription(subscription);
            attachment.CompleteSetup();
            await actor.QueryAsync(_ =>
            {
                if (_entries.TryGetValue(binding.SessionId, out var current) && !current.Attachment.IsRetiring)
                    throw new InvalidOperationException("The native child already has an active host attachment.");
                _entries[binding.SessionId] = entry;
                entry.OpenActivity();
                return ValueTask.FromResult(true);
            }, token).ConfigureAwait(false);
            await _agentSessionCatalog.NotifySessionCreatedAsync(binding.SessionId, token).ConfigureAwait(false);
            PublishSessionCatalogEvent(descriptor);
            PublishSessionLifecycleEvent(binding.SessionId);
        }
        catch { await _forwarding.RetireAsync(attachment).ConfigureAwait(false); throw; }
    }

    private async Task<RuntimeSessionEntry> AttachJournalNativeChildAsync(SessionViewDescriptor session, AgentSessionHandle handle)
    {
        var attachment = _forwarding.RegisterAttachment(session.SessionId, handle.HandleId.ToString(), () => Task.CompletedTask,
            () => _agentHub.StopSessionAsync(handle.HandleId, CancellationToken.None));
        var actor = GetActorForWork(session.SessionId);
        RuntimeSessionEntry? entry = null;
        var projector = new EventProjector(session.SessionId, item => _events.TryPublish(item), item => entry?.ObserveEvent(item));
        entry = new RuntimeSessionEntry(session.SessionId, handle.HandleId, session.Kind, session.Status, handle.ProviderId, session.ResolvedProviderKey,
            session.ProjectRef, session.ParentSessionId, session.CreatedBy, session.CreatedAt, session.Title, session.WorkingDirectory, session.ModelId, session.ReasoningEffort,
            session.AgentPromptId, null, null, [], [], [], Permissions.OwnedDefaultPermissionHandler, Permissions.OwnedDefaultUserInputHandler, null, projector, attachment)
            { NativeBinding = session.NativeBinding };
        projector.Entry = entry;
        attachment.InstallSubscription(await _agentHub.SubscribeSessionEventsAsync(handle.HandleId,
            item => _ = PostAgentEventToActorAsync(actor, session.SessionId, projector, item, entry.ActivityOpen), CancellationToken.None).ConfigureAwait(false));
        attachment.CompleteSetup();
        await actor.QueryAsync(_ => { _entries[session.SessionId] = entry; return ValueTask.FromResult(true); }, CancellationToken.None).ConfigureAwait(false);
        return entry;
    }

    private static void RejectNativeInput(SessionViewDescriptor session)
    {
        if (session.NativeBinding is not null) throw new NotSupportedException("Native child views support history, status and targeted stop; send input through their native parent.");
    }
}
