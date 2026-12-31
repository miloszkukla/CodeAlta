using CodeAlta.Automations;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Worktrees;
using CodeAlta.Desktop.Fleet;
using CodeAlta.Desktop.Mcp;
using CodeAlta.Desktop.Rpc;
using CodeAlta.LiveTool;
using CodeAlta.Orchestration.Hosting;

namespace CodeAlta.Desktop.Native;

internal sealed record NativeWork(WorkItemsService WorkItems, IssuesService Issues, ReviewsService Reviews, WorkflowsService Workflows);

/// <summary>The host lends these to all the panes and windows. It disposes them after the last window closes.</summary>
internal sealed record NativeServices(AltaCommandDispatcher Commands, NativeRemote? Remote, LocalSearchService Search, AutomationsService Automations,
    BookmarksService Bookmarks, ReminderService Reminders, Func<string?, NativeWork> Work,
    DesktopMcpServer Mcp, NativeUiTools Ui, NativeSpeech Speech, NativeBrowser Browser, NativeAgentBrowsers Agents, NativeCanvases Canvases)
{
    internal string? InitialSpaceId { get; init; }

    internal static AutomationService CreateScheduler(CodeAltaHost host, bool developer)
    {
        var runner = new AutomationRunner(host);
        var identity = new InstanceIdentity(new CodeAltaConfigStore(host.CatalogOptions));
        var scheduler = new AutomationService(host.CatalogOptions.ConfigPath, token => host.ProjectCatalog.LoadAsync(token),
            new AutomationStateStore(Path.Combine(host.CatalogOptions.StateRoot, "automations.json"), pausedByDefault: developer),
            runner, TimeProvider.System, TimeZoneInfo.Local, new GitAutomationFeed(),
            () => [.. host.PluginRuntime.ActivePlugins.Select(plugin => plugin.Instance).OfType<CodeAlta.Plugins.Abstractions.IIssueEventSource>()],
            new ShellAutomationCommands(projectId => host.Identities.ResolveAsync(null, projectId).GetAwaiter().GetResult().Environment),
            entry => entry.Definition.Script is { } script ? host.CodeModeScripts.FindHash(script, entry.ProjectPath) : null)
        {
            Integrations = AutomationIntegrationOptions.ForHost(host.CatalogOptions.GlobalRoot, host.Credentials, host.ProjectCatalog.GetProjectSecretScope),
            Work = new RepositoryAutomationWork(() => identity.InstanceId, runner.EnvironmentAsync),
        };
        AutomationBuiltInSources.AddProjectTrigger(scheduler, host.ProjectCatalog);
        scheduler.Sources.Plugins = () => host.PluginRuntime.GetAutomationTriggers();
        return scheduler;
    }

    internal static DesktopAutomationPlacement? Place(AutomationService automations, CodeAltaHost host, NativeRemote? remote, bool developer)
    {
        if (remote is null) return null;
        var fleet = remote.Startup.Fleet;
        var servers = remote.Startup.Servers;
        var placement = new DesktopAutomationPlacement(automations, fleet.Find, host.CatalogOptions.FleetRoot, () => fleet.DeviceId, fleet.SignAutomation)
        {
            ServerRoute = servers.AutomationRoute, PoolMachines = servers.PoolMachines, SignRun = fleet.SignAutomationRun, PausesPlaced = !developer,
        };
        automations.Placement = placement;
        servers.Handover = new DesktopAutomationHandover(automations, token => host.ProjectCatalog.LoadAsync(token)) { Placement = placement };
        fleet.Changed += placement.Poke;
        servers.Changed += placement.Poke;
        return placement;
    }
}
