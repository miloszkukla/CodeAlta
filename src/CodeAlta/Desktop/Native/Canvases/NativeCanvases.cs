using Avalonia.Controls;
using Avalonia.Interactivity;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Native;

internal sealed partial class WorkspacePane
{
    private void CanvasesClick(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        var tab = _window.Active._current;
        var space = tab?.ScopedSpaceId ?? _window.SpaceId;
        LocalSearchHit? selection = null;
        await Services.Canvases.ShowAsync(_window, space, tab?.Project?.Id, tab?.Session?.Id, (owner, item) =>
            (item.PluginKey, item.Id) switch
            {
                ("builtin:search", "search") => async () =>
                {
                    selection = await SearchAsync(owner, space, null);
                    if (selection is not null) owner.Close();
                },
                ("builtin:statistics", "statistics") => () => NativeStatistics.ShowAsync(owner, _host, tab?.Project),
                ("builtin:artifacts", "catalog") => async () =>
                {
                    var projects = _workspace.InSpace(space).Projects.ToList();
                    var choices = new ComboBox
                    {
                        ItemsSource = projects.Select(p => $"{p.Name} · {p.Folder}").ToArray(),
                        SelectedIndex = projects.FindIndex(p => p.Id == tab?.Project?.Id),
                        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                        PlaceholderText = "Choose a project",
                    };
                    if (await LibraryWindow.AskAsync(owner, "Open project artifacts", choices, "Open") &&
                        choices.SelectedIndex >= 0)
                        await OpenArtifactsAsync(owner, projects[choices.SelectedIndex].ForTab(null, space));
                },
                _ => null,
            });
        await OpenHitAsync(selection, space);
    });

    private void StatisticsClick(object? sender, RoutedEventArgs e) => _ = RunAsync(() =>
        NativeStatistics.ShowAsync(_window, _host, _window.Active._current?.Project));
}

/// <summary>One listener per host. A second window must never replace a plugin's existing event stream.</summary>
internal sealed class NativeCanvases(DesktopCanvases broker, string epoch, NativeBrowser? browser = null)
{
    internal NativeBrowser? Browser { get; } = browser;
    internal DesktopPluginModules Modules { get; } = broker.Modules;
    internal CanvasesService Service { get; } = new(broker, epoch);
    internal string Epoch => epoch;

    // The broker scopes an instance when opening it. The selected tab can have a wider context.
    internal CanvasIdentity Identity(string instance) =>
        broker.OpenInstances().Single(open => open.InstanceId == instance).Identity;

    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<string, CanvasEvent> _requests = new();
    private Task _watch = Task.CompletedTask;
    private Task _showing = Task.CompletedTask;
    private CanvasWindow? _dialog;
    private volatile string? _space;
    internal string? Space => _space;

    internal void Attach(string? space)
    {
        _space = space;
        _watch = WatchAsync();
    }

    internal void Focus(string? space) => _space = space;

    internal Task ShowAsync(Window owner, string? space, string? project, string? session,
        Func<Window, CanvasItem, Func<Task>?>? native = null)
    {
        if (_dialog is not null)
        {
            _dialog.Activate();
            return Task.CompletedTask;
        }
        _space = space;
        _dialog = new CanvasWindow(this, epoch, space, project, session, native);
        return _showing = ShowCoreAsync(owner, _dialog);
    }

    private async Task ShowCoreAsync(Window owner, CanvasWindow dialog)
    {
        try { await dialog.ShowDialog(owner); }
        finally
        {
            await dialog.ReleaseAsync();
            _dialog = null;
            if (owner is NativeWindow { IsActive: true } native) Focus(native.SpaceId);
        }
    }

    internal IEnumerable<CanvasEvent> Requests(string? space, string? project, string? session) =>
        _requests.Values.Where(request => request.SpaceId == space &&
            (request.ProjectId is null || request.ProjectId == project) && (request.SessionId is null || request.SessionId == session));

    internal void Forget(string instance) => _requests.Remove(instance);

    private async Task WatchAsync()
    {
        try
        {
            await foreach (var update in Service.WatchAsync(new(epoch), _stop.Token))
            {
                if (_stop.IsCancellationRequested) return;
                if (update is { Kind: "open", InstanceId: { } id })
                {
                    if (_requests.Count >= 128) _requests.Remove(_requests.Keys.First());
                    _requests[id] = update;
                }
                if (update is { Kind: "closed", InstanceId: { } closed }) _requests.Remove(closed);
                _dialog?.Receive(update);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception e) { DesktopLogging.ReportFailure(e, "Could not receive plugin canvas events."); }
    }

    internal async Task StopAsync()
    {
        _stop.Cancel();
        if (_dialog is { IsVisible: true } dialog) dialog.Close();
        await Task.WhenAll(_watch, _showing);
    }
}
