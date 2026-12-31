using System.Text;
using AngleSharp.Html.Parser;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CodeAlta.Desktop.Artifacts;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Native;

/// <summary>Audience pages only carry the compiled content. The presenter DTO also contains private notes.</summary>
internal sealed record AudiencePage(string Id, string Title, bool Light, double Aspect, byte[]? Html)
{
    internal static IReadOnlyList<AudiencePage> Freeze(DesktopAudienceSnapshot snapshot, ArtifactPresentStartResponse show)
    {
        if (show.Status != "ok" || show.ShowId != snapshot.Token || show.FrozenRevision != snapshot.Revision || show.Slides is null)
            throw new InvalidOperationException("The presentation snapshot is no longer available.");
        var pages = new List<AudiencePage>();
        foreach (var slide in show.Slides)
        {
            var key = $"generated/slides/{slide.Id}.html";
            var html = slide.PreviewUrl == snapshot.Prefix + key && snapshot.Files.TryGetValue(key, out var file) ? file.Bytes : null;
            var aspect = slide.Width > 0 && slide.Height > 0 ? Math.Clamp((double)slide.Width / slide.Height, .5, 3) : 16d / 9;
            pages.Add(new(slide.Id, slide.Title, slide.Mode == "light", aspect, html));
        }
        if (pages.Count == 0) throw new InvalidOperationException("The deck has no visible slides.");
        return pages;
    }

    internal sealed record Block(string Kind, string Text, int Step, string? Picture = null);

    internal IReadOnlyList<Block> ReadBlocks()
    {
        var result = new List<Block>();
        if (Html is { Length: > 0 and <= 2 * 1024 * 1024 })
        {
            using var doc = new HtmlParser().ParseDocument(Encoding.UTF8.GetString(Html));
            var root = doc.QuerySelector("section.slide-root");
            if (root?.GetAttribute("data-slide-id") == Id)
            {
                foreach (var hidden in root.QuerySelectorAll("script,style,template,noscript,header,footer")) hidden.Remove();
                foreach (var node in root.QuerySelectorAll("h1,h2,h3,h4,h5,h6,p,li,pre,tr,img").Take(120))
                {
                    if (node.LocalName == "p" && node.ParentElement?.LocalName == "li") continue;
                    var text = node.LocalName switch
                    {
                        "tr" => string.Join("    ", node.Children.Select(cell => cell.TextContent.Trim())),
                        "img" => node.GetAttribute("alt") ?? "",
                        _ => node.TextContent.Trim(),
                    };
                    string? picture = null;
                    if (node.LocalName == "img" && node.GetAttribute("src") is { } src && src.StartsWith("../../assets/", StringComparison.Ordinal))
                        picture = src[6..];
                    if (text.Length == 0 && picture is null) continue;
                    var step = 0;
                    for (var current = node; current is not null && current != root; current = current.ParentElement)
                    {
                        if (int.TryParse(current.GetAttribute("data-step"), out var candidate)) step = Math.Max(step, candidate);
                    }
                    result.Add(new(node.LocalName, text, Math.Clamp(step, 0, 1000), picture));
                }
            }
        }
        if (result.Count == 0) result.Add(new Block("h1", Title, 0));
        return result;
    }
}

/// <summary>Local slide navigation over a frozen audience snapshot, with no HTML execution or disk lookups.</summary>
internal sealed class SlidePresentation : Window
{
    private readonly IReadOnlyList<AudiencePage> _pages;
    private readonly DesktopAudienceSnapshot _snapshot;
    private readonly ContentControl _stage = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly TextBlock _count = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _previous = new() { Content = "Previous" };
    private readonly Button _next = new() { Content = "Next" };
    private readonly List<Bitmap> _pictures = [];
    private readonly List<(Control Item, int Step)> _builds = [];
    private readonly StackPanel _bar;
    internal int Page => _page;
    internal bool Blackout => !_stage.IsVisible;
    internal string PositionLabel => _count.Text ?? "";
    internal bool CanGoBack => _previous.IsEnabled;
    internal bool CanGoForward => _next.IsEnabled;
    internal event Action? Changed;
    private int _page;
    private int _step;
    private int _lastStep;

    internal SlidePresentation(IReadOnlyList<AudiencePage> pages, DesktopAudienceSnapshot snapshot, string active)
    {
        _pages = pages;
        _snapshot = snapshot;
        Title = "Presentation";
        Width = 1120;
        Height = 720;
        MinWidth = 640;
        MinHeight = 400;
        Background = Brushes.Black;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var full = new Button { Content = "Full screen" };
        var finish = new Button { Content = "End show" };
        var bar = _bar = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 12, Margin = new Thickness(12),
            HorizontalAlignment = HorizontalAlignment.Center,
            Children = { _previous, _count, _next, full, finish },
        };
        var grid = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), Children = { _stage, bar } };
        Grid.SetRow(bar, 1);
        Content = grid;
        _previous.Click += (_, _) => Advance(-1);
        _next.Click += (_, _) => Advance(1);
        full.Click += (_, _) => ToggleFullScreen();
        finish.Click += (_, _) => Close();
        AddHandler(KeyDownEvent, (_, e) =>
        {
            e.Handled = true;
            switch (e.Key)
            {
                case Key.Escape:
                    if (WindowState == WindowState.FullScreen) ToggleFullScreen();
                    else Close();
                    break;
                case Key.F11: ToggleFullScreen(); break;
                case Key.B: ToggleBlackout(); break;
                case Key.Home: ShowPage(0); break;
                case Key.End: ShowPage(pages.Count - 1); break;
                case Key.Left or Key.Up or Key.PageUp: Advance(-1); break;
                case Key.Right or Key.Down or Key.PageDown or Key.Space: Advance(1); break;
                default: e.Handled = false; break;
            }
        }, RoutingStrategies.Tunnel);
        Closed += (_, _) => ClearImages();
        var index = pages.ToList().FindIndex(p => p.Id == active);
        ShowPage(Math.Max(index, 0));

    }

    internal void ToggleFullScreen()
    {
        _bar.IsVisible = WindowState == WindowState.FullScreen;
        WindowState = _bar.IsVisible ? WindowState.Normal : WindowState.FullScreen;
    }

    internal void ToggleBlackout()
    {
        _stage.IsVisible = !_stage.IsVisible;
        Changed?.Invoke();
    }

    internal void Advance(int direction)
    {
        _stage.IsVisible = true;
        if (_step + direction >= 0 && _step + direction <= _lastStep)
        {
            _step += direction;
            UpdateBuild();
        }
        else if (_page + direction >= 0 && _page + direction < _pages.Count)
        {
            ShowPage(_page + direction, atEnd: direction < 0);
        }
        else Changed?.Invoke();
    }

    private void UpdateBuild()
    {
        foreach (var (item, step) in _builds) item.Opacity = step <= _step ? 1 : 0;
        _count.Text = $"{_page + 1} / {_pages.Count}" + (_lastStep == 0 ? "" : $"   ·   {_step} / {_lastStep}");
        _previous.IsEnabled = _page != 0 || _step > 0;
        _next.IsEnabled = _page != _pages.Count - 1 || _step < _lastStep;
        Changed?.Invoke();
    }

    internal void ShowPage(int index, bool atEnd = false)
    {
        ClearImages();
        _page = index;
        _builds.Clear();
        _lastStep = 0;
        var page = _pages[index];
        var width = 1024d;
        var body = new StackPanel { Width = 900, Spacing = 15 };
        foreach (var block in page.ReadBlocks())
        {
            var title = block.Kind is "h1" or "h2" or "h3";
            var item = Picture(block.Picture) ?? new TextBlock
            {
                Text = block.Kind == "li" ? "•  " + block.Text : block.Text,
                FontSize = block.Kind switch { "h1" => 55, "h2" => 44, "h3" => 36, "pre" => 21, _ => 28 },
                FontWeight = title ? FontWeight.SemiBold : FontWeight.Normal,
                TextWrapping = TextWrapping.Wrap, Foreground = page.Light ? Brushes.Black : Brushes.White,
            };
            body.Children.Add(item);
            _builds.Add((item, block.Step));
            _lastStep = Math.Max(_lastStep, block.Step);
        }
        _stage.Content = new Viewbox
        {
            Child = new Border
            {
                Width = width, Height = width / page.Aspect, Padding = new Thickness(62, 42),
                Background = new SolidColorBrush(Color.Parse(page.Light ? "#FAF9F5" : "#18233D")),
                Child = new Viewbox { StretchDirection = StretchDirection.DownOnly, HorizontalAlignment = HorizontalAlignment.Left, Child = body },
            },
        };
        _stage.IsVisible = true;
        _step = atEnd ? _lastStep : 0;
        UpdateBuild();
    }

    private Control? Picture(string? path)
    {
        if (path is null || _pictures.Count >= 8 || !_snapshot.Files.TryGetValue(path, out var image)
            || image.ContentType is not ("image/png" or "image/jpeg" or "image/webp")) return null;
        try
        {
            using var data = SkiaSharp.SKData.CreateCopy(image.Bytes);
            using var codec = SkiaSharp.SKCodec.Create(data);
            if (codec is null || (long)codec.Info.Width * codec.Info.Height > 10_000_000) return null;
            using var bytes = new MemoryStream(image.Bytes, writable: false);
            var picture = new Bitmap(bytes);
            _pictures.Add(picture);
            return new Image { Source = picture, MaxHeight = 330, Stretch = Stretch.Uniform };
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException) { return null; }
    }

    private void ClearImages()
    {
        _stage.Content = null;
        foreach (var picture in _pictures) picture.Dispose();
        _pictures.Clear();
    }
}
