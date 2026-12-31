using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Native;

/// <summary>Shows one live instance at a time. Plugin scripts stay in the standard desktop.</summary>
internal sealed partial class CanvasWindow : Window
{
    private sealed record Entry(CanvasItem Item, CanvasOpenRequest Request, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly NativeCanvases _canvases;
    private readonly CanvasesService _service;
    private readonly string _epoch;
    private readonly Func<Window, CanvasItem, Func<Task>?>? _native;
    private readonly string? _space;
    private readonly string? _project;
    private readonly string? _session;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _instance;
    private Entry? _current;
    private int _revision;
    private bool _changing;
    private bool _actions;
    private bool _describing;
    private CancellationToken Token => _stop.Token;

    internal CanvasWindow(NativeCanvases canvases, string epoch, string? space, string? project, string? session,
        Func<Window, CanvasItem, Func<Task>?>? native)
    {
        _native = native;
        _canvases = canvases;
        _service = canvases.Service;
        _epoch = epoch;
        _space = space;
        _project = project;
        _session = session;
        InitializeComponent();
        Activated += (_, _) => _canvases.Focus(_space);
        Opened += (_, _) => List();
        Closed += (_, _) => _stop.Cancel();
    }

    private void List()
    {
        var choices = new List<Entry>();
        var response = _service.ListInSpace(new(_epoch), _space);
        foreach (var item in response.Canvases)
        {
            var label = item.Placement == "Settings" ? $"{item.Title} · Settings" :
                item.Title == item.Plugin ? item.Title : $"{item.Title} · {item.Plugin}";
            if (!label.Contains(Filter.Text?.Trim() ?? "", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var open in _canvases.Requests(_space, _project, _session).Where(r => r.PluginKey == item.PluginKey && r.CanvasId == item.Id))
                choices.Add(new(item, new(_epoch, item.PluginKey, item.Id, _space, open.ProjectId, open.SessionId, open.Key, true),
                    $"Requested · {item.Title} {open.Key}".TrimEnd()));
            choices.Add(new(item, new(_epoch, item.PluginKey, item.Id, _space, _project, _session, null, true), label));
        }
        _changing = true;
        Catalog.ItemsSource = choices;
        Catalog.SelectedItem = choices.FirstOrDefault(e => e.Request == _current?.Request);
        _changing = false;
        if (_current is null)
            Details.Text = response.Status != "ok" ? "Plugin canvases are unavailable." : choices.Count == 0
                ? "No matching canvases in this space." : "Select a canvas to open it for the current project or session.";
    }

    private void FilterChanged(object? sender, TextChangedEventArgs e)
    {
        if (IsVisible) List();
    }

    private void Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (!_changing && Catalog.SelectedItem is Entry entry) _ = RunAsync(() => OpenAsync(entry));
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (!_gate.Wait(0)) return;
        try
        {
            Catalog.IsEnabled = Body.IsEnabled = Description.IsEnabled = Refresh.IsEnabled = false;
            await action();
        }
        catch (OperationCanceledException) when (Token.IsCancellationRequested) { }
        catch (Exception) { Status.Text = "The plugin could not complete this action."; }
        finally
        {
            Catalog.IsEnabled = Body.IsEnabled = Description.IsEnabled = Refresh.IsEnabled = true;
            _gate.Release();
        }
    }

    private async Task OpenAsync(Entry entry)
    {
        if (_current?.Request != entry.Request) await ReleaseCurrentAsync();
        _current = entry;
        var item = entry.Item;
        Heading.Text = item.Title;
        Details.Text = item.Description;
        _describing = false;
        Description.Content = "Description";
        Description.IsVisible = false;
        Body.Content = null;
        if (_native?.Invoke(this, item) is { } show)
        {
            var button = new Button { Content = $"Open {item.Title}", Classes = { "accent" } };
            button.Click += (_, _) => _ = RunAsync(show);
            Body.Content = button;
            Status.Text = item.Plugin;
            return;
        }
        Status.Text = "Opening…";
        if (item.Scope == "Session" && entry.Request.SessionId is null || item.Scope == "Project" && entry.Request.ProjectId is null)
        {
            Status.Text = $"First open a {item.Scope.ToLowerInvariant()} in the workspace.";
            return;
        }
        var result = await _service.OpenAsync(entry.Request, Token);
        if (result.InstanceId is not { } id || result.Status != "ok")
        {
            Status.Text = $"Could not open this canvas ({result.Status}).";
            return;
        }
        _instance = id;
        _canvases.Forget(id);
        Heading.Text = result.Title ?? item.Title;
        Status.Text = result.StatusText;
        Description.IsVisible = item.Describes;
        _actions = result.Actions;
        _revision = result.Revision;
        if (result.Script is not null || result.ScriptProblem is not null)
            Details.Text = "Open the standard desktop for this plugin’s interactive web interface.";
        if (!string.IsNullOrWhiteSpace(result.Html)) Render(result.Html);
        else if (item.Describes) await DescribeAsync(id);
        else Body.Content = new TextBlock { Text = "This plugin did not provide a native fragment.", TextWrapping = TextWrapping.Wrap };
        Scroll.ScrollToHome();
    }

    private void Render(string html)
    {
        var id = _instance;
        Body.Content = CanvasFragment.Render(html, _actions, (name, value, fields) => _ = RunAsync(async () =>
        {
            if (_instance != id || id is null) return;
            var result = await _service.ActionAsync(new(_epoch, id, name, value, fields), Token);
            if (_instance != id) return;
            if (result.Closed) { Clear(); return; }
            if (result.Status != "ok") { Status.Text = $"The plugin declined this action ({result.Status})."; return; }
            if (result.Html is { } next && result.Revision > _revision)
            {
                _revision = result.Revision;
                Render(next);
            }
        }));
    }

    internal void Receive(CanvasEvent change)
    {
        if (Token.IsCancellationRequested) return;
        if (change.Kind is "open" or "plugins" or "closed") List();
        if (change.InstanceId is null || change.InstanceId != _instance) return;
        if (change.Kind == "closed") { Clear(); return; }
        if (change.Kind == "state" && change.State != "ready")
        {
            Body.Content = null;
            Status.Text = "The plugin stopped or changed. Refresh to try again.";
            return;
        }
        if (change.Kind != "update" || change.Revision is { } old && old < _revision) return;
        if (change.StatusText is { } status) Status.Text = status;
        if (change.Title is { } title) Heading.Text = title;
        if (change.Actions is { } actions) _actions = actions;
        if (change.Html is { } html && !_describing) Render(html);
        if (change.Revision is { } revision) _revision = revision;
    }

    private void Describe(object? sender, RoutedEventArgs e)
    {
        if (_describing) Reload(sender, e);
        else if (_instance is { } id) _ = RunAsync(() => DescribeAsync(id));
    }

    private async Task DescribeAsync(string id)
    {
        var response = await _service.DescribeAsync(new(_epoch, id), Token);
        if (_instance != id) return;
        if (response.Markdown is not { Length: > 0 } markdown) { Status.Text = "No description available."; return; }
        _describing = true;
        Description.IsVisible = Body.Content is not null;
        Description.Content = "Back to canvas";
        Body.Content = NativeMarkdown.Render(markdown);
    }

    private void Reload(object? sender, RoutedEventArgs e)
    {
        List();
        if (_current is { } entry && Catalog.SelectedItem is not null) _ = RunAsync(() => OpenAsync(entry));
    }

    private void Done(object? sender, RoutedEventArgs e) => Close();

    private void Clear()
    {
        _instance = null;
        _current = null;
        Status.Text = "Canvas closed";
        Body.Content = null;
        Heading.Text = "Choose a canvas";
        Description.IsVisible = false;
        List();
    }

    private async Task ReleaseCurrentAsync()
    {
        var id = _instance;
        _instance = null;
        if (id is not null) await _service.CloseAsync(new(_epoch, id), CancellationToken.None);
    }

    internal async Task ReleaseAsync()
    {
        _stop.Cancel();
        await _gate.WaitAsync();
        try { await ReleaseCurrentAsync(); }
        finally { _gate.Release(); }
    }
}
