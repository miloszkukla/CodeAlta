using System.Collections.Concurrent;
using CodeAlta.Agent;
using CodeAlta.Catalog;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Orchestration.Hosting;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Desktop.Native;

internal sealed record NativeProject(string Id, string Name, string Folder)
{
    internal string? SpaceId { get; init; }
    internal IReadOnlyList<string> Spaces { get; init; } = [];

    internal NativeProject ForTab(NativeSession? session, string? draftSpace)
    {
        // A saved session owns its space, even with All spaces selected. A legacy session
        // may appear in several spaces and follows the one selected for this tab.
        var id = session?.Spaces is [var recorded] ? recorded : draftSpace ?? SpaceId;
        if (id is not null && !Spaces.Contains(id))
            throw new InvalidOperationException("The project no longer belongs to this space. Reopen it before editing artifacts.");
        return this with { SpaceId = id };
    }
}
internal sealed record NativeSession(string Id, string Title, string? ProjectId, string ProviderKey, string? Model, DateTimeOffset UpdatedAt)
{
    internal IReadOnlyList<string> Spaces { get; init; } = [];
    internal string? WorkingDirectory { get; init; }
}

internal sealed record NativeProvider(string Key, string Name, IReadOnlyList<string> Models, string? DefaultModel = null);
internal sealed record NativeWorkspace(IReadOnlyList<NativeProject> Projects, IReadOnlyList<NativeSession> Sessions,
    IReadOnlyList<NativeProvider> Providers, string? DefaultProviderKey)
{
    internal NativeWorkspace InSpace(string? id) => id is null ? this : this with
    {
        Projects = Projects.Where(p => p.Spaces.Contains(id)).ToArray(),
        Sessions = Sessions.Where(s => s.Spaces.Contains(id)).ToArray(),
    };
}

/// <summary>One desktop window's view of the local host. All writes go through the catalog or the session owner.</summary>
internal sealed partial class NativeSessions(CodeAltaHost host)
{
    private readonly DesktopDefaultProvider _defaultProvider = new(host.CatalogOptions);
    private readonly ConcurrentDictionary<string, OwnedSessionCommandReceipt> _sends = new(StringComparer.OrdinalIgnoreCase);

    internal async Task<NativeWorkspace> LoadAsync(CancellationToken token)
    {
        // Use the same session scopes and titles as the web window, without the RPC response size limit.
        var data = await host.WorkspaceReads.ReadSnapshotAsync(token).ConfigureAwait(false);
        var (projects, sessions) = WorkspaceService.WithExistingFolders(data.Projects, data.Sessions, Directory.Exists);
        var byId = projects.Where(p => !p.Archived).ToDictionary(p => p.Id, StringComparer.Ordinal);
        var spaces = await host.SpaceCatalog.LoadAsync(token).ConfigureAwait(false);
        var rows = new List<NativeSession>();
        foreach (var session in sessions.OrderByDescending(s => s.UpdatedAt))
        {
            if (session.ViewState is { Archived: true } or { SideForkOpened: > 0 }) continue;
            var scope = WorkspaceService.ScopeOf(session, data.SessionHeaders, projects);
            var project = scope.ProjectId is { } id ? byId.GetValueOrDefault(id) : null;
            if (scope.ScopeKind != "global" && project is null) continue;
            var kind = project is null ? SessionViewKind.GlobalSession : SessionViewKind.ProjectSession;
            rows.Add(new(session.SessionId, SessionRuntimeService.ListedTitle(session, kind, project), project?.Id,
                session.ProviderKey ?? session.ViewState?.ProviderKey ?? string.Empty,
                session.ModelId ?? session.ViewState?.ModelId, session.UpdatedAt)
            {
                Spaces = SpaceCatalog.SessionSpaces(session.SpaceId, project, spaces),
                WorkingDirectory = session.WorktreePath ?? project?.ProjectPath,
            });
        }

        // Probing one provider must never block the project list or a session of another provider.
        var providers = host.ModelProviderRegistry.ListProviders();
        var states = host.ModelProviderInitializationService.CurrentStates.ToDictionary(s => s.ProviderId);
        return new([.. byId.Values.OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase).Select(p => Project(p, spaces))], rows,
            [.. providers.Select(p => new NativeProvider(p.ProviderId.Value, p.DisplayName,
                Models(p, states.GetValueOrDefault(p.ProviderId)?.Models ?? []), p.DefaultModelId))],
            _defaultProvider.Of(providers)?.ProviderId.Value);
    }

    internal (IReadOnlyList<NativeProvider> Providers, string? DefaultProviderKey) ForDraft(NativeWorkspace workspace, NativeProject? project, string? spaceId = null)
    {
        // A tab can outlive a change of space. Use the same assignment as a fresh draft would use.
        if (project is not null) project = workspace.Projects.FirstOrDefault(p => p.Id == project.Id) ?? project;
        var enabled = _defaultProvider.InSpace(host.ModelProviderRegistry.ListProviders(), spaceId ?? project?.SpaceId);
        var keys = enabled.Select(p => p.ProviderId.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return ([.. workspace.Providers.Where(p => keys.Contains(p.Key))], _defaultProvider.Of(enabled, project?.Folder)?.ProviderId.Value);
    }

    private static NativeProject Project(ProjectDescriptor project, IReadOnlyList<SpaceDescriptor> spaces)
        => new(project.Id, project.DisplayName, project.ProjectPath)
        {
            SpaceId = SpaceCatalog.ResolveSessionSpace(null, project, spaces),
            Spaces = [SpaceDescriptor.DefaultId, .. project.Spaces],
        };

    internal async Task<NativeProject> OpenProjectAsync(string folder, CancellationToken token)
    {
        var path = Path.GetFullPath(folder);
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException("The selected folder is no longer available.");
        var catalog = host.ProjectCatalog;
        var project = await catalog.GetByPathAsync(path, token).ConfigureAwait(false)
            ?? await catalog.UpsertFromPathAsync(path, ProjectOrigins.Window, token).ConfigureAwait(false);
        if (project.Archived) throw new InvalidOperationException("Restore this archived project before opening it.");
        return Project(project, await host.SpaceCatalog.LoadAsync(token).ConfigureAwait(false));
    }

    private ModelProviderDescriptor Provider(string key)
        => host.ModelProviderRegistry.TryGetProvider(new ModelProviderId(key), out var provider) && provider.IsEnabled
            ? provider : throw new InvalidOperationException("Choose an enabled provider.");

    private static string[] Models(ModelProviderDescriptor provider, IReadOnlyList<AgentModelInfo> models)
    {
        var names = models.Select(m => m.Id).Distinct(StringComparer.Ordinal);
        if (models.Count == 0 && provider.DefaultModelId is { Length: > 0 } configured) return [configured];
        return [.. names.OrderByDescending(id => id == provider.DefaultModelId)];
    }

    internal async Task<IReadOnlyList<string>> ModelsAsync(string providerKey, CancellationToken token)
    {
        var provider = Provider(providerKey);
        var models = await host.ModelProviderInitializationService.GetModelsAsync(provider.ProviderId, token).ConfigureAwait(false);
        return Models(provider, models);
    }

    internal async Task<NativeSession> CreateAsync(string? projectId, string providerKey, CancellationToken token, string? spaceId = null)
    {
        var project = projectId is null ? null : await host.ProjectCatalog.GetByIdAsync(projectId, token).ConfigureAwait(false);
        if (projectId is not null && (project is null || project.Archived || !Directory.Exists(project.ProjectPath)))
            throw new InvalidOperationException("The selected project is no longer available.");
        var provider = Provider(providerKey);
        var space = await host.SpaceCatalog.ResolveSessionSpaceAsync(spaceId, projectId, token).ConfigureAwait(false);
        if (spaceId is not null && (space.Id != spaceId || (project is not null && spaceId != SpaceDescriptor.DefaultId && !project.Spaces.Contains(spaceId))))
            throw new InvalidOperationException("The selected space changed. Reopen this project in its new space.");
        if (!host.RuntimeService.IsProviderInSpace(providerKey, space.Id))
            throw new InvalidOperationException("This provider isn't enabled in the project's space.");
        token.ThrowIfCancellationRequested();
        var session = await host.Commands.CreateDraftSessionAsync(project, provider, null, spaceId: space.Id).ConfigureAwait(false);
        return new(session.SessionId, session.Title, session.ProjectRef, session.ResolvedProviderKey,
            session.ModelId ?? provider.DefaultModelId, session.UpdatedAt) { WorkingDirectory = project?.ProjectPath, Spaces = [space.Id] };
    }

    internal async Task<SessionViewDescriptor> GetSessionAsync(string sessionId, CancellationToken token)
        => await host.RuntimeService.TryGetActiveSessionDescriptorAsync(sessionId, token).ConfigureAwait(false)
            ?? await host.RuntimeService.TryGetResumableSessionAsync(sessionId, token).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The selected session is no longer available.");

    internal async Task RenameAsync(string sessionId, string title, CancellationToken token)
    {
        var session = await GetSessionAsync(sessionId, token).ConfigureAwait(false);
        if (!await host.Commands.RenameSessionAsync(sessionId, session.ProjectRef, session.WorkingDirectory, title.Trim()).ConfigureAwait(false))
            throw new InvalidOperationException("The session moved or is no longer available.");
    }

    internal async Task ArchiveAsync(string sessionId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var result = await host.Commands.SetSessionArchivedAsync(sessionId, archived: true, withChildren: false).ConfigureAwait(false);
        if (result.Status != "ok") throw new InvalidOperationException($"Could not archive this session ({result.Status}).");
        _sends.TryRemove(sessionId, out _);
    }

    internal async Task<OwnedSessionCommandReceipt?> SendAsync(string sessionId, string text, string? model, CancellationToken token,
        IReadOnlyList<string>? attachments = null, OwnedSessionSelection? prepared = null)
    {
        var session = await GetSessionAsync(sessionId, token).ConfigureAwait(false);
        if (prepared is not null && prepared.ProviderKey != session.ResolvedProviderKey)
            throw new InvalidOperationException("The session provider changed. Review the next prompt settings.");
        // A different model chosen in the composer gets its own supported effort. The agent and
        // permission choices still apply to this send and are validated again by the command owner.
        var effort = model == prepared?.ModelId ? prepared?.ReasoningEffort : null;
        var check = await host.Commands.CheckSelectionAsync(sessionId, model, effort, prepared?.AgentPromptId,
            prepared?.PermissionMode, token).ConfigureAwait(false);
        if (check.Selection is not { } selection || check.Choices is not { } choices)
            throw new InvalidOperationException($"The session's model or prompt is unavailable ({check.Status}).");

        var files = attachments is { Count: > 0 } ? await ReadAttachmentsAsync(attachments, token).ConfigureAwait(false) : null;
        if (files is not null)
        {
            var selected = selection.ModelId ?? choices.Current.ModelId;
            if (selected is null) throw new InvalidOperationException("Choose a model to send attachments.");
            if (files.Any(f => f.MediaType == "image/png") && choices.Models.FirstOrDefault(m => m.Id == selected)?.ImageInput != true)
                throw new InvalidOperationException("Choose a model that supports images.");
            if (selection.ModelId is null) selection = selection with { ModelId = selected, ReasoningEffort = choices.Current.ReasoningEffort };
        }

        var request = new OwnedTextSendRequest(Guid.NewGuid().ToString("D"), sessionId, text)
        {
            Selection = selection, Skills = true, Images = files,
            References = session.ProjectRef is { } project ? new(project, session.WorkingDirectory) : null,
        };
        var admission = host.Commands.AdmitSend(request, token);
        if (admission.Kind == OwnedSessionCommandAdmissionKind.Busy)
        {
            // Busy also covers a session reserved for deletion, compaction or another control.
            if (!host.RuntimeService.IsSessionActivelyRunning(sessionId, out _))
                throw new InvalidOperationException("The session is busy. Wait for it to be ready and send again.");
            // The durable queue uses the active selection and accepts only files already owned by the session.
            if (prepared is not null || model is not null && choices.Current.ModelId != model)
                throw new InvalidOperationException("Wait for this turn to finish before using different prompt settings.");
            var copies = new List<AgentInputItem>();
            foreach (var file in files ?? [])
            {
                var copy = await PromptAttachmentInput.SaveCopyAsync(session, host.CatalogOptions, file, token).ConfigureAwait(false);
                // The model can change before a queued prompt runs. Keep a text version for that model
                // and for a confidential session, which can only send a pseudonymized document.
                if (PromptAttachmentInput.NeedsConversion(copy.MediaType, null))
                    await new AttachedDocumentConverter().ConvertAsync(copy.Path, token).ConfigureAwait(false);
                copies.Add(copy.MediaType == "image/png" ? new AgentInputItem.LocalImage(copy.Path, copy.Title, copy.MediaType)
                    : new AgentInputItem.LocalFile(copy.Path, copy.Title, copy.MediaType));
            }
            await host.RuntimeService.QueuePromptAsync(session, text, "queue", null, copies, token).ConfigureAwait(false);
            return null;
        }
        var receipt = Receipt(admission);
        _sends[sessionId] = receipt;
        return receipt;
    }

    private static OwnedSessionCommandReceipt Receipt(OwnedSessionCommandAdmission admission)
        => admission.Receipt ?? throw new InvalidOperationException($"The session declined this request ({admission.Kind}).");

    internal async Task AbortAsync(string sessionId, CancellationToken token)
    {
        // Bind cancellation to the original operation, including the time spent attaching the provider.
        // A run resumed from the queue has a run identity, but no receipt in this window.
        var id = Guid.NewGuid().ToString("D");
        OwnedSessionCommandAdmission admission;
        if (_sends.TryGetValue(sessionId, out var send) && !send.Completion.IsCompleted)
        {
            admission = host.Commands.AdmitAbort(new(id, send.OperationId), token);
        }
        else
        {
            var state = await host.RuntimeService.GetCurrentStateAsync(sessionId, token).ConfigureAwait(false);
            if (state.Entry is not { ActiveRunId: { } run } entry) return;
            admission = host.Commands.AdmitAbortRun(new(id, sessionId, state.RuntimeInstanceId, entry.AttachmentGeneration, run), token);
        }
        var result = await Receipt(admission).Completion.WaitAsync(token).ConfigureAwait(false);
        if (result.Outcome == OwnedSessionCommandOutcome.Failed)
            throw new InvalidOperationException($"Could not stop the turn ({result.Code}).");
    }
}
