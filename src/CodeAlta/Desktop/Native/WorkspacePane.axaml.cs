using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Orchestration.Hosting;

namespace CodeAlta.Desktop.Native;

internal sealed partial class WorkspacePane : UserControl
{
    private readonly NativeWindow _window;
    private readonly DesktopLaunchOptions _options;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly List<SessionTab> _tabs = [];
    private CodeAltaHost _host = null!;
    private NativeSessions _sessions = null!;
    private NativeWorkspace _workspace = new([], [], [], null);
    private GlobalConfigService _config = null!;
    private ProviderLoginService _login = null!;
    private string _epoch = "";
    private SessionTab? _current;
    private bool _changing;
    private int _revision;

    internal WorkspacePane(NativeWindow window, DesktopLaunchOptions options)
    {
        _window = window;
        _options = options;
        InitializeComponent();
        Profile.Text = options.Developer ? "Developer" : options.Profile is null ? "Local" : "Profile";
        ToolTip.SetTip(Profile, options.CatalogRoot);
        Logo.Text = WelcomeLogo();
        Tools.CloseRequested += ShowChat;
        GotFocus += (_, _) =>
        {
            if (Sidebar.IsKeyboardFocusWithin || _window.Active == this) return;
            _window.Active = this;
            _window.MainPane.RebuildExplorer();
        };
        AddHandler(KeyDownEvent, Shortcut, RoutingStrategies.Tunnel);
    }

    private static string WelcomeLogo()
    {
        using var font = typeof(WorkspacePane).Assembly.GetManifestResourceStream("CodeAlta.Assets.3d.flf")!;
        using var reader = new StreamReader(font);
        // Match the web welcome screen's one-column spacing with the same embedded FIGlet asset.
        var lines = reader.ReadToEnd().ReplaceLineEndings("\n").Split('\n');
        var header = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var height = int.Parse(header[1], System.Globalization.CultureInfo.InvariantCulture);
        var first = 1 + int.Parse(header[5], System.Globalization.CultureInfo.InvariantCulture);
        var end = lines[first][^1];
        return string.Join("\n", Enumerable.Range(0, height).Select(row =>
            string.Join(" ", "CodeAlta".Select(letter =>
                lines[first + (letter - ' ') * height + row].TrimEnd(end).Replace(header[0][5], ' '))).TrimEnd()));
    }

    internal void OnReady(CodeAltaHost host, GlobalConfigService configuration, ProviderLoginService login, string epoch)
    {
        _host = host;
        _sessions = _window.Sessions;
        Machines.IsEnabled = _window.Services?.Remote is not null;
        Automations.IsEnabled = _window.Services is not null;
        _config = configuration;
        _login = login;
        _epoch = epoch;
        if (_window.MainPane != this || _window.MainWindow != _window)
        {
            _workspace = _window.MainPane == this ? _window.MainWindow.MainPane._workspace : _window.MainPane._workspace;
            Sidebar.IsVisible = _window.MainPane == this;
            if (_window.SpaceId is { } inherited) Profile.Text = inherited;
            Shell.IsVisible = true;
            Splash.IsVisible = false;
            return;
        }
        _ = RunAsync(async () =>
        {
            IndexWorkspaceCommands();
            await ReloadAsync();
            _lifetime.Token.ThrowIfCancellationRequested();
            var spaces = (await _host.SpaceCatalog.LoadAsync(_lifetime.Token)).ToDictionary(s => s.Id, s => s.Name);
            var folder = _options.Projects.FirstOrDefault();
            var project = folder is null ? null : await _sessions.OpenProjectAsync(folder, _lifetime.Token);
            if (project is not null && !_workspace.Projects.Any(p => p.Id == project.Id)) await ReloadAsync();
            _lifetime.Token.ThrowIfCancellationRequested();
            Shell.IsVisible = true;
            Splash.IsVisible = false;
            _window.RestoreLayout(spaces);
            if (_window.SpaceId is { } initial) Profile.Text = spaces.GetValueOrDefault(initial) ?? initial;
            if (_current is null || _options.Prompt is not null || _window.Services?.InitialSpaceId is not null ||
                project is not null && _window.Active._current?.Project?.Id != project.Id)
                Open(project, null);
            if (_options.Prompt is { } prompt) Prompt.Text = prompt;
            if (_options.DeepLinkUrl is { } url) OpenLink(url);
        });
    }

    internal void OnFailed(string message)
    {
        Shell.IsVisible = false;
        Splash.IsVisible = true;
        Startup.Text = message;
        Loading.IsVisible = false;
    }

    internal bool NeedsConfirmation()
    {
        SavePrompt();
        return _remoteWindow?.HasUnsavedChanges == true || Tools.HasUnsavedChanges || Tools.HasRunningTerminals || _tabs.Any(tab => tab.NeedsConfirmation);
    }

    internal async Task OnStoppingAsync()
    {
        await _lifetime.CancelAsync();
        foreach (var tab in _tabs) tab.Cancel();
        if (_window.Services is { } services)
            await Task.WhenAll(SessionIds.Select(services.Agents.RevokeAsync));

        if (_remoteWindow is { } remote) await remote.ShutDownAsync();
        if (_browser is { } browser) await browser.ShutDownAsync();
        await Tools.ShutDownAsync();
        Splash.IsVisible = true;
        Shell.IsVisible = false;
        Startup.Text = "Closing workspace…";
    }

    private async Task RunAsync(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (_lifetime.IsCancellationRequested) return;
            var text = error is InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException
                ? error.Message : "This operation failed. Check the CodeAlta log and try again.";
            if (Splash.IsVisible) OnFailed(text);
            else ShowError(text);
        }
    }

    private void ShowError(string text)
    {
        ErrorBanner.IsVisible = true;
        Problem.Text = text;
    }

    private void Dismiss(object? sender, RoutedEventArgs e) => ErrorBanner.IsVisible = false;

    private async Task ReloadAsync()
    {
        var revision = ++_revision;
        var data = await _sessions.LoadAsync(_lifetime.Token);
        if (revision != _revision || _lifetime.IsCancellationRequested) return;
        foreach (var pane in _window.AllPanes) pane.UpdateWorkspace(data);
    }

    private void UpdateWorkspace(NativeWorkspace data)
    {
        _workspace = data;
        foreach (var tab in _tabs)
        {
            if (tab.Project is { } project && data.Projects.FirstOrDefault(p => p.Id == project.Id) is { } updated)
                tab.Project = updated;
            if (tab.Session is { } session && data.Sessions.FirstOrDefault(s => s.Id == session.Id) is { } current)
                tab.Session = current;
        }
        if (_current?.Project is { } activeProject) Scope.Text = activeProject.Name;
        RebuildExplorer();
        RebuildTabs();
    }

    private void Refresh(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        SavePrompt();
        await ReloadAsync();
        if (_current is { } tab) SetProvider(tab);
    });

    private void SearchChanged(object? sender, TextChangedEventArgs e) => RebuildExplorer();

    private void RebuildExplorer()
    {
        if (Explorer is null) return;
        _changing = true;
        try
        {
            var items = WorkspaceRow.Filter(_workspace.InSpace(_window.SpaceId), Search.Text, DateTimeOffset.Now).ToList();
            Explorer.ItemsSource = items;
            var active = _window.Active._current;
            ChatsButton.Classes.Set("chosen", active is { Project: null, Session: null });
            Explorer.SelectedItem = items.FirstOrDefault(r => r.Project?.Id == active?.Project?.Id && r.Session?.Id == active?.Session?.Id);
        }
        finally { _changing = false; }
    }

    private void ExplorerSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (!_changing && Explorer.SelectedItem is WorkspaceRow row)
            _window.Active.Open(row.Project, row.Session);
    }

    private void OpenFolder(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        var folders = await _window.StorageProvider.OpenFolderPickerAsync(new() { Title = "Open project folder" });
        if (folders.FirstOrDefault()?.TryGetLocalPath() is not { } path) return;
        var project = await _sessions.OpenProjectAsync(path, _lifetime.Token);
        Search.Text = "";
        await ReloadAsync();
        _window.Active.Open(project, null);
    });

    private void OpenChat(object? sender, RoutedEventArgs e) => _window.Active.Open(null, null);
    private void NewSession(object? sender, RoutedEventArgs e) => Open(_current?.Project, null, newDraft: true);

    private void Open(NativeProject? project, NativeSession? session, bool newDraft = false, string? space = null)
    {
        SavePrompt();
        if (session is not null)
        {
            foreach (var pane in _window.AllPanes)
            {
                if (pane._tabs.FirstOrDefault(t => t.Session?.Id == session.Id) is not { } existing) continue;
                pane._window.Activate();
                pane.Select(existing);
                return;
            }
        }
        space ??= _window.SpaceId;
        if (space is not null && project is not null && !project.Spaces.Contains(space)) space = null;
        var tab = _tabs.LastOrDefault(t => t.Session?.Id == session?.Id && t.Project?.Id == project?.Id &&
            t.SpaceId == space && (!newDraft || !t.NeedsConfirmation));
        if (tab is null)
        {
            tab = new SessionTab(project, session) { SpaceId = space };
            _tabs.Add(tab);
        }
        Select(tab);
    }

    private void Select(SessionTab tab)
    {
        SavePrompt();
        ShowChat();
        _current = tab;
        _window.Active = this;
        ErrorBanner.IsVisible = false;
        ProjectActions.IsVisible = tab.Project is not null;
        SessionMenu.IsVisible = tab.Session is not null;
        Scope.Text = tab.Project?.Name ?? "Chats";
        ToolTip.SetTip(Scope, tab.Project?.Folder ?? "Chat without a project");
        Prompt.Text = tab.Prompt;
        Prompt.CaretIndex = tab.Prompt.Length;
        SetProvider(tab);
        RenderAttachments(tab);
        RebuildTabs();
        _window.MainPane.RebuildExplorer();
        ResetTranscript();
        RenderConversation(tab);
        if (tab.Session is not null && tab.Watch is null) Watch(tab);
        Prompt.Focus();
    }

    private void RebuildTabs()
    {
        Tabs.Children.Clear();
        _window.UpdateShownSessions();
        foreach (var tab in _tabs)
        {
            var name = tab.Session?.Title ?? $"New session · {tab.Project?.Name ?? "Chats"}";
            var title = new TextBlock { Text = name, MaxWidth = 210, TextTrimming = TextTrimming.CharacterEllipsis };
            var select = new Button { Content = title, Classes = { "flat" } };
            ToolTip.SetTip(select, name);
            select.Click += (_, _) => Select(tab);
            var close = new Button { Content = "×", Classes = { "flat", "icon" }, FontSize = 17 };
            AutomationProperties.SetName(close, $"Close {name}");
            close.Click += (_, _) => _ = RunAsync(() => CloseTabAsync(tab));
            var group = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Children = { select, close } };
            if (tab.Session is { } session && _window.Services?.Agents.Allowed(session.Id) == true)
            {
                var access = new Button { Content = "Agent browser", FontSize = 11, Classes = { "flat" }, Foreground = Brush.Parse("#78D9B6") };
                ToolTip.SetTip(access, "Agent browser access is on for this session. Inspect tabs or revoke access.");
                access.Click += (_, _) => { Select(tab); _ = RunAsync(ShowAgentBrowserAsync); };
                group.Children.Insert(1, access);
            }
            var border = new Border { Child = group, CornerRadius = new CornerRadius(6) };
            if (tab == _current)
            {
                border.Background = Brush.Parse("#2A3853");
                Avalonia.Threading.Dispatcher.UIThread.Post(() => border.BringIntoView(), Avalonia.Threading.DispatcherPriority.Loaded);
            }
            Tabs.Children.Add(border);
            tab.Caption = title;
            tab.UpdateCaption();
        }
    }

    private async Task CloseTabAsync(SessionTab tab)
    {
        SavePrompt();
        if (tab.Archiving) return;
        if (tab.HasActiveWork)
        {
            ShowError("Wait for the session to finish or stop it before closing this tab.");
            return;
        }
        if (tab.HasDraft && !await ConfirmAsync("Discard prompt?", "The unsent text and file selection will be lost.", "Discard")) return;
        RemoveTab(tab);
    }

    private void RemoveTab(SessionTab tab, bool moving = false)
    {
        var index = _tabs.IndexOf(tab);
        if (index < 0) return;
        _tabs.RemoveAt(index);
        tab.Cancel();
        if (!moving && tab.Session is { } session) _window.Services?.Agents.Release(session.Id);
        if (_current != tab) RebuildTabs();
        else if (_tabs.Count > 0) Select(_tabs[Math.Min(index, _tabs.Count - 1)]);
        else Open(tab.Project, null);
    }

    private void ShowChat()
    {
        Tools.IsVisible = false;
        ConversationBar.IsVisible = true;
        Chat.IsVisible = true;
    }

    private void ToolClick(object? sender, RoutedEventArgs e) => OpenTools((string)((Button)sender!).Tag!);

    private void OpenTools(string tab)
    {
        if (_current?.Project is not { } project) return;
        Tools.Open(_host, project.Id, tab, _current.Session);
        Tools.IsVisible = true;
        ConversationBar.IsVisible = false;
        Chat.IsVisible = false;
    }

    private void Shortcut(object? sender, KeyEventArgs e)
    {
        if (_current is null || !Shell.IsVisible) return;
        if (Tools.IsVisible && Tools.IsTerminalFocused) return;
        var command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (!Tools.IsVisible && FindBar.IsVisible && e.Key == Key.Escape) EndFind(this, e);
        else if (FindText.IsFocused && e.Key == Key.Enter) FindMatch(e.KeyModifiers == KeyModifiers.Shift ? -1 : 1);
        else if (e.Key == Key.Enter && Prompt.IsFocused && (e.KeyModifiers == KeyModifiers.None || e.KeyModifiers == command))
            SendClick(this, e);
        else if (e.Key == Key.Escape && Tools.IsVisible) ShowChat();
        else if (e.Key == Key.F && e.KeyModifiers == (command | KeyModifiers.Shift)) SearchClick(this, e);
        else if (e.Key == Key.G && e.KeyModifiers == (command | KeyModifiers.Shift)) OpenTools("Git");
        else if (e.Key == Key.Tab && e.KeyModifiers is KeyModifiers.Control or (KeyModifiers.Control | KeyModifiers.Shift))
            Select(_tabs[(_tabs.IndexOf(_current) + (e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1) + _tabs.Count) % _tabs.Count]);
        else if (e.Key == Key.N && e.KeyModifiers == (command | KeyModifiers.Shift)) NewWindow(this, e);
        else if (e.Key == Key.OemBackslash && e.KeyModifiers == command) SplitRight(this, e);
        else if (e.KeyModifiers != command) return;
        else if (e.Key == Key.O) OpenFolder(this, e);
        else if (e.Key == Key.N) NewSession(this, e);
        else if (e.Key == Key.F && !Tools.IsVisible && _current.Session is not null) FindMessages(this, e);
        else if (e.Key == Key.P) { _window.MainPane.Search.Focus(); _window.MainPane.Search.SelectAll(); }
        else if (e.Key == Key.W && !Tools.IsVisible) _ = RunAsync(() => CloseTabAsync(_current));
        else return;
        e.Handled = true;
    }
}
