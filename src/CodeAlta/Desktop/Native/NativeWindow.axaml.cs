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

internal sealed partial class NativeWindow : Window
{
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

    internal NativeWindow(DesktopLaunchOptions options)
    {
        _options = options;
        InitializeComponent();
        Profile.Text = options.Developer ? "Developer" : options.Profile is null ? "Local" : "Profile";
        ToolTip.SetTip(Profile, options.CatalogRoot);
        Logo.Text = WelcomeLogo();
        Tools.CloseRequested += ShowChat;
        AddHandler(KeyDownEvent, Shortcut, RoutingStrategies.Tunnel);
    }

    private static string WelcomeLogo()
    {
        using var font = typeof(NativeWindow).Assembly.GetManifestResourceStream("CodeAlta.Assets.3d.flf")!;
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
        _sessions = new(host);
        _config = configuration;
        _login = login;
        _epoch = epoch;
        _ = RunAsync(async () =>
        {
            await ReloadAsync();
            _lifetime.Token.ThrowIfCancellationRequested();
            var folder = _options.Projects.FirstOrDefault();
            var project = folder is null ? null : await _sessions.OpenProjectAsync(folder, _lifetime.Token);
            if (project is not null && !_workspace.Projects.Any(p => p.Id == project.Id)) await ReloadAsync();
            Shell.IsVisible = true;
            Splash.IsVisible = false;
            Open(project, null);
            if (_options.Prompt is { } prompt) Prompt.Text = prompt;
        });
    }

    internal void OnFailed(string message)
    {
        Shell.IsVisible = false;
        Splash.IsVisible = true;
        Startup.Text = message;
        Loading.IsVisible = false;
    }

    internal Task<bool> ConfirmCloseAsync()
    {
        SavePrompt();
        if (!Tools.HasUnsavedChanges && !Tools.HasRunningTerminals && !_tabs.Any(tab => tab.NeedsConfirmation))
            return Task.FromResult(true);
        return ConfirmAsync("Close CodeAlta?", "Closing stops running work and terminals and discards unsaved edits and prompts.", "Close");
    }

    internal async Task OnStoppingAsync()
    {
        await _lifetime.CancelAsync();
        foreach (var tab in _tabs) tab.Cancel();
        _host?.RuntimeService.SetShownSessions([]);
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
        _workspace = data;
        foreach (var tab in _tabs)
        {
            if (tab.Session is { } session && data.Sessions.FirstOrDefault(s => s.Id == session.Id) is { } current)
                tab.Session = current;
        }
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
            var items = WorkspaceRow.Filter(_workspace, Search.Text, DateTimeOffset.Now).ToList();
            Explorer.ItemsSource = items;
            Explorer.SelectedItem = items.FirstOrDefault(r => r.Project?.Id == _current?.Project?.Id && r.Session?.Id == _current?.Session?.Id);
        }
        finally { _changing = false; }
    }

    private void ExplorerSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (!_changing && Explorer.SelectedItem is WorkspaceRow row) Open(row.Project, row.Session);
    }

    private void OpenFolder(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new() { Title = "Open project folder" });
        if (folders.FirstOrDefault()?.TryGetLocalPath() is not { } path) return;
        var project = await _sessions.OpenProjectAsync(path, _lifetime.Token);
        Search.Text = "";
        await ReloadAsync();
        Open(project, null);
    });

    private void OpenChat(object? sender, RoutedEventArgs e) => Open(null, null);
    private void NewSession(object? sender, RoutedEventArgs e) => Open(_current?.Project, null, newDraft: true);

    private void Open(NativeProject? project, NativeSession? session, bool newDraft = false)
    {
        SavePrompt();
        var tab = _tabs.LastOrDefault(t => t.Session?.Id == session?.Id && t.Project?.Id == project?.Id &&
            (!newDraft || !t.NeedsConfirmation));
        if (tab is null)
        {
            tab = new SessionTab(project, session);
            _tabs.Add(tab);
        }
        Select(tab);
    }

    private void Select(SessionTab tab)
    {
        SavePrompt();
        ShowChat();
        _current = tab;
        ErrorBanner.IsVisible = false;
        ProjectActions.IsVisible = tab.Project is not null;
        SessionMenu.IsVisible = tab.Session is not null;
        Scope.Text = tab.Project?.Name ?? "Chats";
        ToolTip.SetTip(Scope, tab.Project?.Folder ?? "Chat without a project");
        ChatsButton.Classes.Set("chosen", tab.Project is null && tab.Session is null);
        Prompt.Text = tab.Prompt;
        Prompt.CaretIndex = tab.Prompt.Length;
        SetProvider(tab);
        RenderAttachments(tab);
        RebuildTabs();
        RebuildExplorer();
        ResetTranscript();
        RenderConversation(tab);
        if (tab.Session is not null && tab.Watch is null) Watch(tab);
        Prompt.Focus();
    }

    private void RebuildTabs()
    {
        Tabs.Children.Clear();
        _host.RuntimeService.SetShownSessions(_tabs.Where(t => t.Session is not null).Select(t => t.Session!.Id));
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
        if (tab.Sending || tab.Conversation is { Busy: true } or { Request: not null })
        {
            ShowError("Wait for the session to finish or stop it before closing this tab.");
            return;
        }
        if (tab.HasDraft && !await ConfirmAsync("Discard prompt?", "The unsent text and file selection will be lost.", "Discard")) return;
        RemoveTab(tab);
    }

    private void RemoveTab(SessionTab tab)
    {
        var index = _tabs.IndexOf(tab);
        if (index < 0) return;
        _tabs.RemoveAt(index);
        tab.Cancel();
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
        else if (e.Key == Key.G && e.KeyModifiers == (command | KeyModifiers.Shift)) OpenTools("Git");
        else if (e.KeyModifiers != command) return;
        else if (e.Key == Key.O) OpenFolder(this, e);
        else if (e.Key == Key.N) NewSession(this, e);
        else if (e.Key == Key.F && !Tools.IsVisible && _current.Session is not null) FindMessages(this, e);
        else if (e.Key == Key.P) { Search.Focus(); Search.SelectAll(); }
        else if (e.Key == Key.W && !Tools.IsVisible) _ = RunAsync(() => CloseTabAsync(_current));
        else return;
        e.Handled = true;
    }
}
