using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CodeAlta.Browser.Drivers;
using CodeAlta.Desktop.Browser;

namespace CodeAlta.Desktop.Native;

internal sealed partial class WorkspacePane
{
    private NativeBrowserWindow? _browser;
    private void BrowserClick(object? sender, RoutedEventArgs e) => _ = RunAsync(() => BrowseAsync(_window, null));

    private async Task BrowseAsync(Window owner, string? url)
    {
        if (_browser is not null) return;
        var browser = _browser = new NativeBrowserWindow(Services.Browser, url);
        try { await browser.ShowDialog(owner); }
        finally
        {
            await browser.ShutDownAsync();
            _browser = null;
        }
    }
}

internal sealed partial class NativeBrowserWindow : Window
{
    private static readonly TimeSpan NavigationTimeout = TimeSpan.FromSeconds(30);
    private static readonly ScreenshotRequest Capture = new() { Format = "jpeg", Quality = 88 };
    private readonly CancellationTokenSource _closed = new();
    private readonly NativeBrowser _browser;
    private readonly NativeCanvasScript? _canvas;
    private readonly SemaphoreSlim _input = new(1, 1);
    private Task _lifetime = Task.CompletedTask;
    private IBrowserContext _context = null!;
    private IBrowserPage? _page;
    private IBrowserPage[] _pages = [];
    private string[] _titles = [];
    private PageDialog? _dialog;
    private (int Width, int Height) _size;
    private Bitmap? _image;
    private readonly HashSet<IBrowserPage> _loading = [];
    private string? _url;
    private long _navigation;
    private int _frameGeneration;

    // A delayed pointer event or paste must never reach the page that replaced its intended target.
    private bool CurrentFrame(IBrowserPage page) => page == _page && _image is not null &&
        _navigation == page.Navigations && _url == page.Url && !_loading.Contains(page) && page.Dialog is null;
    private bool _changing;
    private CancellationToken Token => _closed.Token;

    internal NativeBrowserWindow(NativeBrowser browser, string? url, NativeCanvasScript? canvas = null)
    {
        _browser = browser;
        _canvas = canvas;
        InitializeComponent();
        if (canvas is not null)
        {
            Navigation.IsVisible = false;
            CanvasHeader.IsVisible = true;
            Title = $"Plugin canvas · {canvas.Title} · CodeAlta";
            CanvasTitle.Text = canvas.Title;
            Empty.Text = "Opening interactive canvas…";
        }
        Location.LostFocus += (_, _) => Location.Text = _page?.Url;
        Opened += (_, _) => _lifetime = StartAsync(url);
        Closed += (_, _) =>
        {
            _closed.Cancel();
            ClearFrame();
        };
        AddHandler(KeyDownEvent, Shortcut, RoutingStrategies.Tunnel);
    }

    internal async Task ShutDownAsync()
    {
        if (IsVisible) Close();
        _closed.Cancel();
        await _lifetime;
    }

    private async Task StartAsync(string? url)
    {
        try
        {
            await Task.Run(() => _browser.RunAsync(context => Dispatcher.UIThread.InvokeAsync(async () =>
            {
                _context = context;
                var page = await context.NewPageAsync(false, Token);
                Select(page);
                if (_canvas is not null)
                {
                    await page.NavigateAsync(NativeCanvasScript.Document, NavigationTimeout, Token);
                    ShowAddress(page);
                    Viewport.Focus();
                }
                else
                {
                    Navigation.IsEnabled = true;
                    if (url is null) Location.Focus();
                    else Navigate(url);
                }
                await RefreshAsync();
            }), Token, _canvas));
        }
        catch (Exception e)
        {
            if (Token.IsCancellationRequested) return;
            Navigation.IsEnabled = false;
            Empty.IsVisible = true;
            Empty.Text = "The browser is unavailable";
            Status.Text = e is InvalidOperationException ? e.Message : "Check that Chrome, Edge or Chromium can start and try again.";
            ClearFrame();
        }
    }

    private async Task RefreshAsync()
    {
        byte[]? last = null;
        while (!Token.IsCancellationRequested && !_context.IsClosed)
        {
            var pages = _context.Pages.Where(p => !p.IsClosed).ToArray();
            if (pages.Length == 0) { Close(); return; }
            if (_canvas is not null)
            {
                if (pages.Length != 1 || _page is null || _page != pages[0] || _page.Navigations != _navigation ||
                    _page.Url != NativeCanvasScript.Document || _page.Dialog is not null) { Close(); return; }
                await _canvas.ExchangeAsync(_page, Token);
                var heading = _canvas.Title;
                if (CanvasTitle.Text != heading)
                {
                    CanvasTitle.Text = heading;
                    Title = $"Plugin canvas · {heading} · CodeAlta";
                }
                Status.Text = _canvas.Status;
            }
            if (_page is null || !pages.Contains(_page)) Select(pages[^1]);
            var page = _page!;
            var titles = pages.Select((p, index) => $"{index + 1}  {(p.Title.Length > 0 ? p.Title : p.Url)}").ToArray();
            if (!_pages.SequenceEqual(pages) || !_titles.SequenceEqual(titles))
            {
                _changing = true;
                _pages = pages;
                Pages.ItemsSource = _titles = titles;
                Pages.SelectedIndex = Array.IndexOf(pages, page);
                _changing = false;
            }
            if (_url != page.Url || _navigation != page.Navigations) ShowAddress(page);
            if (page.Dialog != _dialog)
            {
                _dialog = page.Dialog;
                Question.IsVisible = _dialog is not null;
                Message.Text = _dialog?.Message;
                Answer.IsVisible = _dialog?.Type == "prompt";
                Answer.Text = _dialog?.DefaultValue;
            }
            // Measure the parent. Until the first frame arrives the Image has no intrinsic size.
            // Keep at most one frame in flight, and stop capturing hidden or blocked pages.
            if (WindowState != WindowState.Minimized && _dialog is null && !_loading.Contains(page) && page.Url != BrowserAddress.Blank &&
                PageSurface.Bounds is { Width: > 1, Height: > 1 } bounds)
            {
                try
                {
                    var generation = _frameGeneration;
                    var size = (Math.Min(2560, (int)bounds.Width), Math.Min(1600, (int)bounds.Height));
                    if (_size != size)
                    {
                        await page.EmulateAsync(new() { Viewport = (size.Item1, size.Item2, 1, false, false, false) }, Token);
                        if (generation != _frameGeneration) continue;
                        _size = size;
                    }
                    var bytes = await page.ScreenshotAsync(Capture, Token);
                    if (generation != _frameGeneration || Token.IsCancellationRequested || page.Url != _url ||
                        page.Navigations != _navigation || page.Dialog is not null) continue;
                    if (_image is null || !bytes.AsSpan().SequenceEqual(last))
                    {
                        last = bytes;
                        using var stream = new MemoryStream(bytes, writable: false);
                        var next = new Bitmap(stream);
                        Viewport.Source = next;
                        _image?.Dispose();
                        _image = next;
                        Empty.IsVisible = false;
                    }
                }
                catch (Exception) when (!Token.IsCancellationRequested)
                {
                    // A frame can disappear between a navigation and its first paint.
                    if (_page == page && !page.IsClosed) Status.Text = "Waiting for the web page…";
                    await Task.Delay(200, Token);
                }
            }
            await Task.Delay(IsActive ? 95 : 450, Token);
        }
        if (!Token.IsCancellationRequested) Close();
    }

    private void ShowAddress(IBrowserPage page)
    {
        ClearFrame();
        _url = page.Url;
        _navigation = page.Navigations;
        if (!Location.IsKeyboardFocusWithin) Location.Text = _url;
        Status.Text = _url;
        Empty.IsVisible = true;
        Empty.Text = _url == BrowserAddress.Blank ? "Enter a web address to start browsing" : "Loading…";
    }

    private void ClearFrame()
    {
        _frameGeneration++;
        Viewport.Source = null;
        _image?.Dispose();
        _image = null;
        _size = default;
        _press = null;
    }

    private void Select(IBrowserPage page)
    {
        _page = page;
        ShowAddress(page);
        Location.Text = _url;
        _changing = true;
        Pages.SelectedIndex = Array.IndexOf(_pages, page);
        _changing = false;
        if (page.Url == BrowserAddress.Blank) { Location.Focus(); Location.SelectAll(); }
        else Viewport.Focus();
    }

    private async Task RunAsync(Func<IBrowserPage, CancellationToken, Task> action, bool input = false)
    {
        var page = _page;
        if (page is null || Token.IsCancellationRequested) return;
        var generation = _frameGeneration;
        try
        {
            if (input) await _input.WaitAsync(Token);
            try
            {
                if (input && (generation != _frameGeneration || !CurrentFrame(page))) return;
                if (page == _page && !page.IsClosed) await action(page, Token);
            }
            finally { if (input) _input.Release(); }
        }
        catch (Exception e)
        {
            if (!Token.IsCancellationRequested && page == _page)
                Status.Text = e is InvalidOperationException ? e.Message : "The page couldn’t complete that action.";
        }
    }

    private void CloseCanvas(object? sender, RoutedEventArgs e) => Close();

    private void ChoosePage(object? sender, SelectionChangedEventArgs e)
    {
        var index = Pages.SelectedIndex;
        if (_changing || index < 0 || index >= _pages.Length) return;
        Select(_pages[index]);
        _ = RunAsync((p, t) => p.BringToFrontAsync(t));
    }

    private void NewPage(object? sender, RoutedEventArgs e) => _ = RunAsync(async (_, t) => Select(await _context.NewPageAsync(false, t)));
    private void ClosePage(object? sender, RoutedEventArgs e) => _ = RunAsync((p, t) => p.CloseAsync(t));
    private void Back(object? sender, RoutedEventArgs e) => ChangePage((p, t) => p.TraverseAsync(-1, NavigationTimeout, t));
    private void Forward(object? sender, RoutedEventArgs e) => ChangePage((p, t) => p.TraverseAsync(1, NavigationTimeout, t));
    private void Reload(object? sender, RoutedEventArgs e) => ChangePage((p, t) => p.ReloadAsync(false, NavigationTimeout, t));
    private void Accept(object? sender, RoutedEventArgs e) => _ = RunAsync((p, t) => p.HandleDialogAsync(true, Answer.Text, t));
    private void Dismiss(object? sender, RoutedEventArgs e) => _ = RunAsync((p, t) => p.HandleDialogAsync(false, null, t));
    private void Go(object? sender, RoutedEventArgs e) => Navigate(Location.Text);
    private void LocationKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; Navigate(Location.Text); }
        if (e.Key == Key.Escape) { e.Handled = true; Location.Text = _url; Viewport.Focus(); }
    }

    private void Navigate(string? text)
    {
        try
        {
            var url = _browser.Address(text).AbsoluteUri;
            ChangePage((page, token) => page.NavigateAsync(url, NavigationTimeout, token));
        }
        catch (InvalidOperationException failure)
        {
            Location.Text = _page?.Url;
            Status.Text = failure.Message;
        }
    }

    private void ChangePage(Func<IBrowserPage, CancellationToken, Task> navigate) => _ = RunAsync(async (page, token) =>
    {
        if (!_loading.Add(page)) return;
        try
        {
            Viewport.Focus();
            ClearFrame();
            Status.Text = Empty.Text = "Loading…";
            Empty.IsVisible = true;
            await navigate(page, token);
        }
        finally
        {
            _loading.Remove(page);
            if (_page == page && !token.IsCancellationRequested) ShowAddress(page);
        }
    });
}
