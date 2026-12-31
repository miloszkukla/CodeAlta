using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;

namespace CodeAlta.Desktop.Native;

internal sealed partial class WorkspacePane
{
    private void AgentBrowserClick(object? sender, RoutedEventArgs e) =>
        _ = RunAsync(_window.Active.ShowAgentBrowserAsync);

    private async Task ShowAgentBrowserAsync()
    {
        if (_current is not { Archiving: false } tab || tab.Sending && tab.Session is null) return;
        SavePrompt();
        var dialog = new NativeAgentBrowserWindow(Services.Agents, tab.Session,
            tab.Project?.Name ?? "Global chat", tab.ProviderKey, CreateDraftAsync);
        await dialog.ShowDialog(_window);
        if (_tabs.Contains(tab)) RebuildTabs();

        // A new session gets a stable identity only after the user explicitly grants access.
        async Task<NativeSession> CreateDraftAsync(CancellationToken token)
        {
            if (_current != tab || tab.ProviderKey is not { } key || tab.Sending || tab.Archiving)
                throw new InvalidOperationException("Select an enabled provider for this draft and try again.");
            if (tab.Session is not null) return tab.Session;
            tab.Sending = true;
            UpdateComposer(tab);
            try
            {
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
                tab.Session = await _sessions.CreateAsync(tab.Project?.Id, key, lifetime.Token, tab.SpaceId);
                lifetime.Token.ThrowIfCancellationRequested();
                if (!_tabs.Contains(tab)) throw new OperationCanceledException();
                RebuildTabs();
                Watch(tab);
                if (_current == tab) SessionMenu.IsVisible = true;
                return tab.Session;
            }
            finally
            {
                tab.Sending = false;
                if (_current == tab) UpdateComposer(tab);
            }
        }
    }
}

internal sealed partial class NativeAgentBrowserWindow : Window
{
    private readonly NativeAgentBrowsers _agents;
    private readonly Func<CancellationToken, Task<NativeSession>> _create;
    private readonly CancellationTokenSource _closed = new();
    private NativeSession? _session;
    private readonly string _scope;
    private Bitmap? _preview;
    private bool _changing;

    internal NativeAgentBrowserWindow(NativeAgentBrowsers agents, NativeSession? session, string project, string? provider,
        Func<CancellationToken, Task<NativeSession>> create)
    {
        _agents = agents;
        _session = session;
        _scope = $"{project}  ·  {provider ?? "No provider selected"}";
        _create = create;
        InitializeComponent();
        Refresh();
        Closed += (_, _) =>
        {
            _closed.Cancel();
            ClearPreview();
        };
    }

    private void ClearPreview()
    {
        Preview.Source = null;
        Preview.IsVisible = false;
        _preview?.Dispose();
        _preview = null;
    }

    private void Refresh()
    {
        var id = _session?.Id;
        var allowed = _agents.Allowed(id);
        var browser = _agents.Current(id);
        SessionName.Text = _session?.Title ?? "New session";
        Scope.Text = id is null ? _scope : $"{_scope}\n{id}";
        Status.Text = !allowed ? "Access off" : browser is null ? "Access allowed · Tools inactive" :
            $"Access allowed  ·  {browser.Target.Browser.Name}  ·  Isolated  ·  {browser.PageCount} tabs";
        Notice.Text = !_agents.Available ? "The Browser plugin is unavailable in this workspace." :
            allowed ? "Browser tools attach on the next turn. During a turn the agent can use alta browser activate." :
            id is null ? "Allowing access creates a session for this draft without sending your prompt." :
            "The agent cannot access the browser while this setting is off.";
        ChangeAccess.Content = allowed ? "Revoke and close tabs" : id is null ? "Create session and allow" : "Allow for this session";
        ChangeAccess.IsEnabled = !_changing && (allowed || _agents.Available);
        ChangeAccess.Classes.Set("accent", !allowed);
        Activity.IsVisible = allowed;
        var tabs = browser?.Tabs ?? [];
        Pages.Text = tabs.Count == 0 ? "No open tabs." :
            string.Join("\n", tabs.Take(40).Select(tab => $"{(tab.Selected ? "●" : "○")}  {ShortTitle(tab.Title)}  ·  {Origin(tab.Url)}"));
        Capture.IsEnabled = !_changing && tabs.Count != 0;
    }

    private static string Origin(string address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri.Authority : "Local page";

    private static string ShortTitle(string title) => (title.Length > 120 ? title[..120] + "…" : title).ReplaceLineEndings(" ");

    private void ChangeClick(object? sender, RoutedEventArgs e) => _ = ChangeAsync();
    private async Task ChangeAsync()
    {
        if (_changing) return;
        _changing = true;
        ChangeAccess.IsEnabled = false;
        ClearPreview();
        string? failure = null;
        try
        {
            if (_session is { } current && _agents.Allowed(current.Id))
                await _agents.RevokeAsync(current.Id);
            else
            {
                _session ??= await _create(_closed.Token);
                await _agents.AllowAsync(_session, _closed.Token);
            }
        }
        catch (OperationCanceledException) { failure = "Access was canceled."; }
        catch (Exception ex) { failure = ex is InvalidOperationException ? ex.Message : "Could not enable the browser for this session."; }
        finally
        {
            _changing = false;
            if (!_closed.IsCancellationRequested)
            {
                Refresh();
                if (failure is not null) Notice.Text = failure;
            }
        }
    }

    private void CaptureClick(object? sender, RoutedEventArgs e) => _ = CaptureAsync();
    private async Task CaptureAsync()
    {
        if (_session is not { } session || !_agents.Allowed(session.Id) || !Capture.IsEnabled) return;
        ClearPreview();
        Capture.IsEnabled = false;
        try
        {
            var bytes = await _agents.CaptureAsync(session.Id, _closed.Token);
            if (_closed.IsCancellationRequested || !_agents.Allowed(session.Id)) return;
            using var stream = new MemoryStream(bytes, writable: false);
            Refresh();
            Preview.Source = _preview = new Bitmap(stream);
            Preview.IsVisible = true;
            Notice.Text = "Read-only snapshot of the agent’s selected page.";
        }
        catch (Exception)
        {
            if (!_closed.IsCancellationRequested)
            {
                Refresh();
                Notice.Text = "Could not capture that page. Refresh and try again.";
            }
        }
    }

    private void RefreshClick(object? sender, RoutedEventArgs e)
    {
        ClearPreview();
        Refresh();
    }

    private void CloseClick(object? sender, RoutedEventArgs e) => Close();
}
