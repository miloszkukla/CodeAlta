using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Orchestration.Hosting;
using CodeAlta.Plugins;

namespace CodeAlta.Desktop.Native;

/// <summary>One catalog dialog, scoped to the project selected when it opened.</summary>
internal sealed partial class NativeExtensions : IAsyncDisposable
{
    private const string Skills = "Skills", Folders = "Skill folders", Plugins = "Plugins", Servers = "MCP servers";
    private readonly string _epoch;
    private readonly NativeProject? _project;
    private readonly string? _spaceId;
    private readonly PluginsService _plugins;
    private readonly SkillsService _skills;
    private readonly McpServersService _mcp;
    private readonly IReadOnlyList<BuiltInPluginDefinition> _builtIns;

    internal NativeExtensions(CodeAltaHost host, GlobalConfigService config, DesktopLaunchOptions options, string epoch, NativeProject? project, string? spaceId = null)
    {
        _epoch = epoch;
        _project = project;
        _spaceId = project?.SpaceId ?? spaceId;
        _builtIns = DesktopPlugins.BuiltInsFor(options.Profile);
        _plugins = new PluginsService(host.ProjectCatalog, epoch, host.PluginRuntime)
        {
            ProviderTypes = config.PluginProviderTypes,
            Sessions = host.RuntimeService.ListOverview,
            Verifier = host.Credentials?.Verifier,
        };
        _skills = new SkillsService(host.ProjectCatalog, host.SkillCatalog, options.OtherToolsHome, epoch)
        {
            Spaces = host.SpaceCatalog,
            Mcp = () => host.PluginRuntime?.ActivePlugins.Select(static p => p.Instance).OfType<CodeAlta.Plugin.Mcp.McpPlugin>().FirstOrDefault(),
            McpHome = options.McpHome,
            PromptSkills = host.RuntimeService.ListPromptSkillsAsync,
            PromptSkillAliases = host.RuntimeService.PromptSkillAliasesOf,
        };
        _mcp = new McpServersService(host.ProjectCatalog, epoch, options.McpHome,
            new McpHostSecrets(host.ModelProviderRegistry.SecretIssued, host.ModelProviderRegistry.BoundSecrets,
                host.AgentHub.SecretMasker is { } masker ? masker.MaskText : null));
    }

    public async ValueTask DisposeAsync()
    {
        _plugins.CloseReviews();
        await _mcp.CloseAsync();
    }

    internal LibraryWindow CreateWindow()
    {
        var section = Skills;
        string Title() => $"Extensions  /  {section}  ·  {_project?.Name ?? "Global"}";
        var view = new LibraryWindow(Title(), "No entries in this scope.", token => section switch
        {
            Plugins => PluginsAsync(token),
            Servers => ServersAsync(token),
            _ => SkillsAsync(section == Folders, token),
        });
        foreach (var category in new[] { Skills, Folders, Plugins, Servers })
        {
            view.Command(category, window =>
            {
                section = category;
                window.FindControl<TextBlock>("Heading")!.Text = window.Title = Title();
                window.FindControl<TextBox>("Query")!.Text = "";
                return Task.CompletedTask;
            });
        }
        view.Command("New…", window => section switch
        {
            Servers => EditServerAsync(window, null),
            Folders => AddFolderAsync(window),
            _ => CreateAsync(window, section == Plugins),
        });
        return view;
    }

    private static void Check(string status, string? message = null)
    {
        if (status != "ok") throw new InvalidOperationException(message ?? status switch
        {
            "config_invalid" => "Repair the configuration file before making changes.",
            "read_only" or "repository_locked" => "This setting is managed by another source or repository.",
            "stale" or "stale_epoch" => "The selection has changed. Refresh and try again.",
            "policy_failed" => "The server was saved but its policy could not be updated. Check the configuration.",
            "policy_overridden" or "overridden" => "Another policy overrides the new setting. Refresh to see the effective policy.",
            _ => $"Could not complete the operation ({status.Replace('_', ' ')}).",
        });
    }

    private static string State(bool enabled) => enabled ? "Enabled" : "Disabled";
    private static string Toggle(bool enabled) => enabled ? "Disable" : "Enable";

    private static LibraryEntry Note(string title, string subtitle, string detail) =>
        new(title, subtitle, _ => Task.FromResult(detail));

    private static void Diagnostics(List<LibraryEntry> entries, IEnumerable<PluginsProblem>? problems, int omitted)
    {
        foreach (var problem in problems ?? [])
            entries.Add(Note($"Check {problem.Kind}", problem.Scope ?? "Configuration", $"{problem.Path}\n\n{problem.Message}"));
        if (omitted > 0) entries.Add(Note("Listing limit", $"{omitted} omitted", "The catalog is too large to show all entries."));
    }

    private ComboBox Scope(bool space = false)
    {
        var scopes = new List<string> { "Global" };
        if (space && _spaceId is not null) scopes.Add("Space");
        if (_project is not null) scopes.Add("Project");
        return Choices(scopes, scopes[^1]);
    }

    private static ComboBox Choices(IEnumerable<string> values, string value) =>
        new() { ItemsSource = values.ToArray(), SelectedItem = value, HorizontalAlignment = HorizontalAlignment.Stretch };

    private static TextBlock Label(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };

    private static StackPanel Field(string title, Control control)
    {
        AutomationProperties.SetName(control, title);
        return new() { Spacing = 4, Children = { Label(title), control } };
    }

    private static ScrollViewer Form(params Control[] fields)
    {
        var form = new StackPanel { Spacing = 10 };
        foreach (var field in fields) form.Children.Add(field);
        return new ScrollViewer { MaxHeight = 450, Content = form };
    }

    private async Task CreateAsync(LibraryWindow view, bool plugin)
    {
        var scope = Scope();
        var name = new TextBox { MaxLength = 128 };
        var description = new TextBox { MaxLength = plugin ? 512 : 1024 };
        var form = Form(Field("Scope", scope), Field(plugin ? "Plugin ID" : "Skill name", name), Field("Description", description),
            Label(plugin ? "This creates a local plugin from the starter template. CodeAlta can start it immediately with your account’s permissions." : "Create a SKILL.md template in the selected scope."));
        if (!await LibraryWindow.AskAsync(view, plugin ? "New source plugin" : "New skill", form, "Create")) return;
        if (plugin)
        {
            var result = await _plugins.CreateAsync(new(_epoch, _project?.Id, scope.SelectedItem as string, name.Text, description.Text), view.Token);
            Check(result.Status, result.Message);
        }
        else
        {
            var result = await _skills.CreateAsync(new(_epoch, _project?.Id, scope.SelectedItem as string, name.Text, description.Text), view.Token);
            Check(result.Status, result.Message);
        }
    }
}
