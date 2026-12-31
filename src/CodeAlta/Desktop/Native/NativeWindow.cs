using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Platform;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Orchestration.Hosting;

namespace CodeAlta.Desktop.Native;

/// <summary>One top-level workspace. Panes share a host and a set of open sessions across all its windows.</summary>
internal sealed partial class NativeWindow : Window
{
    private readonly DesktopLaunchOptions _options;
    private readonly List<NativeWindow> _windows;
    private readonly Grid _layout = new();
    private CodeAltaHost? _host;
    private GlobalConfigService _config = null!;
    private ProviderLoginService _login = null!;
    private string _epoch = "";
    private bool _shutdown;
    private bool _closing;

    internal NativeWindow MainWindow { get; }
    internal WorkspacePane MainPane { get; }
    internal WorkspacePane? Secondary { get; private set; }
    internal WorkspacePane Active { get; set; }
    internal string? SpaceId { get; set; }
    internal NativeServices? Services { get; private set; }
    internal NativeSessions Sessions { get; private set; } = null!;
    internal IEnumerable<WorkspacePane> AllPanes => _windows.SelectMany(w => w._layout.Children.OfType<WorkspacePane>());
    internal bool IsClosing => _shutdown;
    internal bool HasOpenDialog => _windows.Any(w => w.OwnedWindows.Any(owned => owned.IsDialog));
    internal NativeWindow ActiveWorkspace => _windows.FirstOrDefault(w => w.IsActive) ?? MainWindow;

    internal NativeWindow(DesktopLaunchOptions options, NativeWindow? owner = null)
    {
        _options = options;
        MainWindow = owner?.MainWindow ?? this;
        _windows = owner?._windows ?? [];
        SpaceId = owner?.SpaceId;
        _windows.Add(this);
        Activated += (_, _) => Services?.Canvases.Focus(SpaceId);
        Title = "CodeAlta";
        using var icon = AssetLoader.Open(new Uri("avares://alta/Assets/alta.png"));
        Icon = new WindowIcon(icon);
        Width = 1280;
        Height = 820;
        MinWidth = 920;
        MinHeight = 600;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        MainPane = Active = new WorkspacePane(this, options);
        _layout.Children.Add(MainPane);
        Content = _layout;
        if (owner is not null)
        {
            OnReady(owner._host!, owner._config, owner._login, owner._epoch, owner.Services);
            Closing += CloseSecondaryWindow;
            Closed += (_, _) => { _windows.Remove(this); UpdateShownSessions(); };
        }
    }

    internal void OnReady(CodeAltaHost host, GlobalConfigService configuration, ProviderLoginService login, string epoch,
        NativeServices? services = null)
    {
        _host = host;
        _config = configuration;
        _login = login;
        _epoch = epoch;
        Services = services;
        if (this == MainWindow)
        {
            SpaceId = services?.InitialSpaceId;
            services?.Ui.Attach(this);
            services?.Canvases.Attach(SpaceId);
        }
        Sessions = this == MainWindow ? new(host) : MainWindow.Sessions;
        MainPane.OnReady(host, configuration, login, epoch);
    }

    internal void OnFailed(string message) => MainPane.OnFailed(message);

    internal void UpdateShownSessions() => _host?.RuntimeService.SetShownSessions(
        AllPanes.SelectMany(p => p.SessionIds).Distinct(StringComparer.Ordinal));

    internal WorkspacePane NewWorkspace()
    {
        var child = new NativeWindow(_options, this);
        child.Show();
        if (Position is { } pos) child.Position = new PixelPoint(pos.X + 32, pos.Y + 32);
        return child.MainPane;
    }

    internal WorkspacePane OtherPane(WorkspacePane pane, bool? vertical = null)
    {
        if (Secondary is null)
        {
            Secondary = new WorkspacePane(this, _options);
            Secondary.OnReady(_host!, _config, _login, _epoch);
            vertical ??= true;
        }
        if (vertical is { } sideBySide)
        {
            var splitter = new GridSplitter
            {
                ResizeDirection = sideBySide ? GridResizeDirection.Columns : GridResizeDirection.Rows,
                HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
                Background = Avalonia.Media.Brush.Parse("#343C4A"),
            };
            _layout.Children.Clear();
            _layout.ColumnDefinitions = new(sideBySide ? "*,5,*" : "*");
            _layout.RowDefinitions = new(sideBySide ? "*" : "*,5,*");
            MinWidth = sideBySide ? 1190 : 920;
            MinHeight = sideBySide ? 600 : 820;
            Grid.SetColumn(splitter, sideBySide ? 1 : 0);
            Grid.SetRow(splitter, sideBySide ? 0 : 1);
            Grid.SetColumn(Secondary, sideBySide ? 2 : 0);
            Grid.SetRow(Secondary, sideBySide ? 0 : 2);
            if (sideBySide)
            {
                _layout.ColumnDefinitions[0].Width = new GridLength(1.48, GridUnitType.Star);
                _layout.ColumnDefinitions[0].MinWidth = 715;
                _layout.ColumnDefinitions[2].MinWidth = 460;
            }
            else
            {
                _layout.RowDefinitions[0].MinHeight = _layout.RowDefinitions[2].MinHeight = 390;
            }
            _layout.Children.AddRange([MainPane, splitter, Secondary]);
        }
        return pane == MainPane ? Secondary : MainPane;
    }

    internal async Task MergeAsync()
    {
        if (Secondary is not { } other || !other.CanMerge) return;
        other.TransferAll(MainPane);
        Secondary = null;
        _layout.Children.Clear();
        _layout.ColumnDefinitions = new("*");
        _layout.RowDefinitions = new("*");
        MinWidth = 920;
        MinHeight = 600;
        _layout.Children.Add(MainPane);
        Active = MainPane;
        UpdateShownSessions();
        await other.OnStoppingAsync();
    }

    private async void CloseSecondaryWindow(object? sender, WindowClosingEventArgs e)
    {
        if (_shutdown) return;
        e.Cancel = true;
        if (_closing || MainWindow._shutdown) return;
        _closing = true;
        try
        {
            await Task.Yield();
            if (!_layout.Children.OfType<WorkspacePane>().All(pane => pane.CanCloseDetachedPane())) return;
            if (!await ConfirmCloseAsync()) return;
            if (!_layout.Children.OfType<WorkspacePane>().All(pane => pane.CanCloseDetachedPane())) return;
            await StopPanesAsync();
            Close();
        }
        finally { _closing = false; }
    }

    internal Task<bool> ConfirmCloseAsync()
    {
        var panes = this == MainWindow ? AllPanes : _layout.Children.OfType<WorkspacePane>();
        if (!panes.Any(p => p.NeedsConfirmation())) return Task.FromResult(true);
        return this == MainWindow
            ? MainPane.ConfirmAsync("Close CodeAlta?", "Closing all windows stops running work and terminals and discards unsaved edits and prompts.", "Close all")
            : MainPane.ConfirmAsync("Close this window?", "Unsaved edits and prompts will be discarded, and the window’s terminals will stop.", "Close window");
    }

    private async Task StopPanesAsync()
    {
        if (_shutdown) return;
        _shutdown = true;
        await Task.WhenAll(_layout.Children.OfType<WorkspacePane>().Select(p => p.OnStoppingAsync()));
    }

    internal async Task OnStoppingAsync()
    {
        if (!_shutdown && this == MainWindow && _layoutReady) SaveLayout();
        if (Services is not null && this == MainWindow) await Services.Canvases.StopAsync();
        foreach (var child in _windows.Where(w => w != this).ToArray())
        {
            await child.StopPanesAsync();
            child.Close();
        }
        await StopPanesAsync();
        _host?.RuntimeService.SetShownSessions([]);
    }
}
