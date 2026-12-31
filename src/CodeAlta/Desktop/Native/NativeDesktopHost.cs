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
        Func<CodeAltaHost, GlobalConfigService, ProviderLoginService, string, Task> show, CancellationToken token, nint owner = 0)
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
        var projects = new ProjectCatalog(catalog);
        var settings = new PluginSettingsStore(catalog.ConfigPath,
            id => projects.GetByIdAsync(id).GetAwaiter().GetResult() is { Archived: false } project ? project.ProjectPath : null);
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
            McpPorts = new McpPortRecord(isolated ? Path.Combine(launch.DataRoot, "mcp-ports") : McpPortRecord.DefaultFolder()),
            StartPlugins = !isolated, PluginSafeMode = DesktopPlugins.SafeMode,
            PluginEnvironment = FrozenDictionary<string, string?>.Empty,
            PluginFrontend = PluginFrontends.Desktop, PluginAuthoringProfile = PluginAuthoringProfile.Terminal,
            PluginBuiltIns = DesktopPlugins.BuiltInsFor(launch.Profile),
            PluginServices = isolated ? null : new DesktopPluginServices(pluginAlta, pluginUi, settings: settings),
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

        var epoch = Guid.NewGuid().ToString("D");
        store = new CodeAltaConfigStore(host.CatalogOptions);
        var reviews = new ReviewService(profile.StateRoot);
        host.RuntimeService.Reviews = reviews;
        var items = new WorkItemService(store, profile.StateRoot);
        items.PlanDeleted += (project, folder, path) => ReviewsService.ForgetPlan(reviews, host.Commands.Asks, project, folder, path);
        var bookmarks = new BookmarkService(host.ApplicationDatabase, new SessionJournalBookmarks(host.SessionViewCatalog.JournalStore.CreateSessionStore()));
        using var bookmarkLife = new DesktopBookmarks(bookmarks, retention, host.RuntimeService);
        await using var reminders = new ReminderService(host.WorkspaceReads, host.Commands, host.RuntimeService, epoch, retention);
        var commands = DesktopAltaTools.Attach(host, reminders.Reminders, pluginAlta,
            worktrees: new GitWorktreeService(host.CatalogOptions, store), workItems: items,
            commands: new AltaCommandReviewPolicy(AcceptsCommands: false),
            documentation: new ShippedDocumentation(new FileSystemPromptContentLocator().GetRoots(new()).ShippedUserGuideRoot),
            bookmarks: bookmarks, reviews: reviews, reviewPolicy: new RuntimeAltaReviewPolicy(host.RuntimeService),
            providers: new DesktopAltaProviderConfiguration(store, host.ModelProviderRegistry, profile.GlobalRoot, types, models, () => policies?.RefreshSoon()));
        await host.SpaceCatalog.SeedAsync(token).ConfigureAwait(false);
        if (launch.Projects.Count != 0)
        {
            var warnings = new List<string>();
            var opening = new DesktopProjectOpening((_, _) => { }, warnings.Add);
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
        try
        {
            token.ThrowIfCancellationRequested();
            _ = providers.StartInitialization(); // Joined by DrainAsync below, independent of loading the sessions.
            await show(host, config, login, epoch).ConfigureAwait(false);
        }
        finally
        {
            host.BeginShutdownControls();
            await Task.WhenAll(login.CloseAsync(), providers.DrainAsync(), bookmarkLife.Loaded).ConfigureAwait(false);
        }
    }
}
