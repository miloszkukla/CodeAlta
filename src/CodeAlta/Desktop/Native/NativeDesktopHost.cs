using System.Collections.Frozen;
using CodeAlta.Agent;
using CodeAlta.Agent.Harness;
using CodeAlta.Agent.ModelCatalog;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Bookmarks;
using CodeAlta.Catalog.Documentation;
using CodeAlta.Catalog.Reviews;
using CodeAlta.Catalog.WorkItems;
using CodeAlta.Catalog.Worktrees;
using CodeAlta.Core.IO;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Desktop.Mcp;
using CodeAlta.Hosting;
using CodeAlta.LiveTool;
using CodeAlta.Orchestration.Hosting;
using CodeAlta.Orchestration.Runtime;
using CodeAlta.Orchestration.Runtime.SystemPrompts;
using CodeAlta.Plugins;
using CodeAlta.Plugins.Abstractions;
using XenoAtom.Logging;

namespace CodeAlta.Desktop.Native;

/// <summary>Composes CodeAlta's desktop services without starting a browser or an RPC transport.</summary>
internal static class NativeDesktopHost
{
    // The callback borrows the services until the window closes. All their dependencies stay
    // alive until the host finishes, including when a close interrupts startup.
    internal static async Task RunAsync(DesktopLaunchOptions launch, CodeAltaSingleInstanceGuard lease,
        Func<CodeAltaHost, GlobalConfigService, ProviderLoginService, string, NativeServices, Task> show, CancellationToken token, nint owner = 0)
    {
        token.ThrowIfCancellationRequested();
        var profile = CodeAltaInstanceProfile.Create(launch.CatalogRoot, launch.Developer);
        var recovery = new ConfigRecoveryService(profile.GlobalRoot, new TextFileCodec());
        if (!await recovery.ReloadAsync().ConfigureAwait(false) || !recovery.IsReady)
            throw new InvalidDataException($"Check the configuration file at {recovery.ConfigPath} and restart CodeAlta.");

        var roots = launch.Owned;
        var isolated = roots.Home is not null;
        var catalog = new CatalogOptions
        {
            GlobalRoot = profile.GlobalRoot, StateRoot = profile.StateRoot, OtherToolEnvironment = launch.ToolEnvironment,
        };
        var store = new CodeAltaConfigStore(catalog);
        await using var models = new ModelsDevCatalogService(new ModelsDevCatalogServiceOptions
        {
            CacheFilePath = Path.Combine(profile.GlobalRoot, "cache", "model-catalog", "models_dev_db.json"),
        });
        if (!isolated) models.StartBackgroundRefresh();
        await using var endpoints = new LoopbackHarnessToolEndpoints(LogManager.GetLogger("CodeAlta.Desktop.ToolEndpoints"));
        var types = new PluginModelProviderTypes(endpoints) { ModelCatalog = models };
        CopilotManagedPolicySource? policies = null;
        var pluginAlta = new PluginAltaServiceBridge();
        var retention = new SessionRetentionProtection();
        using var pluginUi = new DesktopPluginUi(retention);
        using var broker = new DesktopCanvases(pluginUi);
        pluginUi.Modules = broker.Modules;
        var projects = new ProjectCatalog(catalog);
        var settings = new PluginSettingsStore(catalog.ConfigPath,
            id => projects.GetByIdAsync(id).GetAwaiter().GetResult() is { Archived: false } project ? project.ProjectPath : null);
        var ports = new McpPortRecord(isolated ? Path.Combine(launch.DataRoot, "mcp-ports") : McpPortRecord.DefaultFolder());
        DesktopMcpServer? listening = null;
        var relay = new Search.DesktopSearchRelay();
        var journals = DesktopPlugins.CreateJournalCatalog(catalog);
        var agents = new NativeAgentBrowsers(catalog);
        var builtIns = DesktopPlugins.BuiltInsFor(launch.Profile).Select(definition => definition.Id == "statistics"
            ? DesktopPlugins.StatisticsDefinition(journals, new StatisticsArchiveStore(catalog.StateRoot)) : definition)
            .Append(Search.DesktopSearchPlugin.Definition(relay))
            .Append(DesktopPlugins.BrowserDefinition(agents.Host, PluginFrontends.Desktop)).ToArray();
        var browser = new NativeBrowser(() => DesktopBrowser.ReservedPorts(DesktopMcpEndpoint.For(launch).Port,
            listening?.ListeningPort, [.. ports.Current(), .. agents.Host.DebuggingPorts]));
        agents.Host.ReservedPorts = browser.ReservedPorts;
        await using var host = await CodeAltaHost.CreateAsync(new CodeAltaHostOptions
        {
            GlobalRoot = profile.GlobalRoot, StateRoot = profile.StateRoot, CurrentProjectPath = roots.Project,
            IsDeveloper = launch.Developer, HasInteractiveUi = true, ReadsUserHome = launch.OtherToolsHome is not null,
            DiscoveryScope = roots.Home is not null && roots.Instructions is not null ? new SessionDiscoveryScope(roots.Home, roots.Instructions) : null,
            BuiltInSkillRoot = roots.Builtin,
            StartupScratchpadCleanup = new ScratchpadStartupCleanup(profile, lease),
            SessionLeaseOwner = SessionLeaseOwner.DesktopKind, FollowExternalSessions = true,
            RetentionProtection = retention, AppliesSpaceIdentities = true,
            // A session must ask the user before executing a command or changing files.
            ReviewOwnedCommandPermissions = true, AutoApproveOwnedPermissions = false,
            EnableOwnedAsks = true, EnableOwnedUserInput = true,
            CredentialPrompts = !launch.Developer && !isolated, CredentialsDeveloperInstance = launch.Developer,
            UserPresenceVerifier = isolated ? null : Credentials.SystemUserPresence.ForThisSystem(() => owner),
            WaitForVaultProviders = true,
            McpPorts = ports,
            ReservedLocalPorts = browser.ReservedPorts,
            StartPlugins = !isolated, PluginSafeMode = DesktopPlugins.SafeMode,
            PluginEnvironment = FrozenDictionary<string, string?>.Empty,
            PluginFrontend = PluginFrontends.Desktop, PluginAuthoringProfile = PluginAuthoringProfile.Terminal,
            PluginBuiltIns = builtIns,
            PluginServices = isolated ? null : new DesktopPluginServices(pluginAlta, pluginUi, broker, settings: settings),
            ConfigureModelProviders = registry => ConfiguredModelProviderRegistryBuilder.RegisterConfiguredProviders(
                registry, store, profile.GlobalRoot, models, types),
            ConfigurePluginModelProviders = (registry, runtime) =>
            {
                types.Attach(runtime.GetModelProviderTypes);
                types.RegisterOrReplace(registry, store, profile.GlobalRoot, includeDisabled: false);
            },
            StartManagedPolicies = state => policies = isolated
                ? CopilotManagedPolicySource.StartOffline(state, profile.GlobalRoot, store)
                : CopilotManagedPolicySource.Start(state, profile.GlobalRoot, store,
                    launch.Developer ? Environment.GetEnvironmentVariable("CODEALTA_DEV_COPILOT_MANAGED_SETTINGS") : null),
        }, token).ConfigureAwait(false);

        await using var agentBrowsers = agents;
        agents.Attach(host);
        var epoch = Guid.NewGuid().ToString("D");
        var canvases = new NativeCanvases(broker, epoch, browser);
        broker.Attach(host.PluginRuntime, () => canvases.Space);
        store = new CodeAltaConfigStore(host.CatalogOptions);
        var reviews = new ReviewService(profile.StateRoot);
        host.RuntimeService.Reviews = reviews;
        var items = new WorkItemService(store, profile.StateRoot);
        items.PlanDeleted += (project, folder, path) => ReviewsService.ForgetPlan(reviews, host.Commands.Asks, project, folder, path);
        var bookmarks = new BookmarkService(host.ApplicationDatabase, new SessionJournalBookmarks(host.SessionViewCatalog.JournalStore.CreateSessionStore()));
        using var bookmarkLife = new DesktopBookmarks(bookmarks, retention, host.RuntimeService);
        await using var reminders = new ReminderService(host.WorkspaceReads, host.Commands, host.RuntimeService, epoch, retention);
        var worktrees = new GitWorktreeService(host.CatalogOptions, store);
        await using var scheduler = NativeServices.CreateScheduler(host, launch.Developer);
        await using var remote = isolated ? null : new NativeRemote(host, epoch);
        var fleet = remote?.Startup.Fleet;
        var servers = remote?.Startup.Servers;
        await using var placement = NativeServices.Place(scheduler, host, remote, launch.Developer);
        var documentation = new ShippedDocumentation(new FileSystemPromptContentLocator().GetRoots(new()).ShippedUserGuideRoot);
        await using var speech = new NativeSpeech(host.CatalogOptions, epoch, isolated);
        await using var search = Search.DesktopSearch.Start(host, relay, journals, documentation, launch.OtherToolsHome,
            builtIns, null, line => LogManager.GetLogger("CodeAlta.Search").Info(line), mcpHome: launch.McpHome);
        if (speech.Runtime is { } runtime) DesktopApplication.AttachMeaning(search, host, runtime);
        speech.Service.DictatingChanged += active => search.Meaning?.SetDictating(active);
        var commands = DesktopAltaTools.Attach(host, reminders.Reminders, pluginAlta,
            automations: new DesktopAltaAutomations(scheduler, host.ProjectCatalog, acceptsCommands: false, placement,
                servers is null ? null : servers.WaitingRunsAsync),
            worktrees: worktrees, workItems: items,
            machineMoves: fleet?.Moves is { } moves ? new Fleet.DesktopAltaMachineMoves(moves, fleet, host) : null,
            fleet: fleet is null ? null : new Fleet.DesktopAltaFleet(fleet, fleet.Moves?.MachineName ?? Environment.MachineName, DesktopCommandLine.Version)
            {
                Servers = servers, Moves = fleet.Moves, Automations = scheduler, Placement = placement, Host = host,
            },
            commands: new AltaCommandReviewPolicy(AcceptsCommands: false),
            canvases: new DesktopAltaCanvases(broker), documentation: documentation,
            bookmarks: bookmarks, reviews: reviews, reviewPolicy: new RuntimeAltaReviewPolicy(host.RuntimeService),
            providers: new DesktopAltaProviderConfiguration(store, host.ModelProviderRegistry, profile.GlobalRoot, types, models, () => policies?.RefreshSoon()));
        await host.SpaceCatalog.SeedAsync(token).ConfigureAwait(false);
        string? initialSpace = null;
        if (launch.Projects.Count != 0)
        {
            var warnings = new List<string>();
            var opening = new DesktopProjectOpening((_, space) => initialSpace = space, warnings.Add);
            opening.Attach(async args => await commands.InvokeAsync(args, cancellationToken: token).ConfigureAwait(false));
            opening.Request(launch.Projects, launch.Spaces);
            await opening.Completion.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (warnings.Count != 0) throw new InvalidOperationException(string.Join(Environment.NewLine, warnings));
        }

        var config = new GlobalConfigService(store, host.ModelProviderRegistry, profile.GlobalRoot, epoch)
        {
            Saved = () => { policies?.RefreshSoon(); items.NotifyChanged(); launch.Network?.Refresh(); },
            ProvidersChanged = () => policies?.RefreshSoon(),
            SecretChanged = () => host.AgentHub.SecretMasker?.Refresh(),
            ProviderStates = () => host.ModelProviderInitializationService.CurrentStates,
            Spaces = host.SpaceCatalog,
            SessionSpace = (id, cancellation) => host.RuntimeService.GetSessionSpaceAsync(id, cancellation),
            PluginProviderTypes = types, AbortProviderRuns = host.RuntimeService.AbortRunsOfProvidersAsync, ModelCatalog = models,
            RefreshProviderAfterSignIn = (key, cancellation) =>
                host.ModelProviderInitializationService.RefreshProviderAfterChangeAsync(new ModelProviderId(key), cancellation),
        };
        host.PluginRuntime.Changed += (_, _) => _ = config.ApplyPluginProviderChangesAsync();
        if (host.Credentials is { } credentials)
        {
            credentials.Changed += (_, change) => _ = config.ApplySecretsChangedAsync(change.Names);
            host.PluginRuntime.Changed += (_, _) => _ = credentials.RefreshAsync();
        }
        var login = new ProviderLoginService(store, config, profile.GlobalRoot, epoch, _ => policies?.RefreshSoon());
        var providers = new ModelCatalogService(host.ModelProviderRegistry, host.ModelProviderInitializationService, epoch,
            new DesktopDefaultProvider(host.CatalogOptions), models);
        var ui = new NativeUiTools();
        var tools = ui.Tools.Append(DesktopMcpTools.Alta(commands, roots.Project, ui.Refresh)).ToArray();
        await using var mcp = new DesktopMcpServer(DesktopMcpEndpoint.For(launch), () => tools, profile.StateRoot,
            DesktopCommandLine.Version, enabled: launch.McpHost is not null || launch.McpPort is not null)
        {
            Ports = ports,
            ServerInstructions = "CodeAlta Avalonia desktop. Take a snapshot before using the native controls. Use alta with args [\"--help\"] for project and session commands.",
        };
        listening = mcp;
        NativeWork ForSpace(string? spaceId)
        {
            var starter = new WorkItems.SessionStarter(host, worktrees, () => spaceId);
            return new(new WorkItemsService(items, host.ProjectCatalog, new WorkItems.WorkItemRunner(starter, items), epoch),
                new IssuesService(() => [.. host.PluginRuntime.ActivePlugins.Select(plugin => plugin.Instance).OfType<CodeAlta.Plugins.Abstractions.IIssueTrackerSource>()],
                    host.ProjectCatalog, starter, epoch) { Views = new CodeAlta.Catalog.Issues.IssueViewStore() },
                DesktopWorkServices.Reviews(host, reviews, commands, items, starter, epoch),
                DesktopWorkServices.Workflows(host, commands, starter, epoch, () => spaceId));
        }

        search.AttachCommands(commands);
        var services = new NativeServices(commands, remote, DesktopWorkServices.Search(host, search, epoch),
            new AutomationsService(scheduler, host.ProjectCatalog, epoch, host.CodeModeScripts, placement)
            {
                PublishTargets = servers is null ? null : servers.PublishTargetsAsync,
                TeamAutomations = servers is null ? null : servers.TeamAutomationsAsync,
                OpenTeamAutomation = servers is null ? null : servers.OpenTeamAutomationAsync,
            },
            new BookmarksService(bookmarks, BookmarksService.Sessions(host.WorkspaceReads), epoch, host.RetentionProtection),
            reminders, ForSpace, mcp, ui, speech, browser, agents, canvases) { InitialSpaceId = initialSpace };
        try
        {
            token.ThrowIfCancellationRequested();
            await mcp.StartAsync().ConfigureAwait(false);
            scheduler.Start();
            placement?.Start();
            _ = providers.StartInitialization(); // Joined by DrainAsync below, independent of loading the sessions.
            await show(host, config, login, epoch, services).ConfigureAwait(false);
        }
        finally
        {
            host.BeginShutdownControls();
            await Task.WhenAll(login.CloseAsync(), providers.DrainAsync(), bookmarkLife.Loaded).ConfigureAwait(false);
        }
    }
}
