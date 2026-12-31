using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using CodeAlta.Desktop.Artifacts;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Native;

/// <summary>Speaker controls stay in the private window. Only the frozen audience pages go to the second screen.</summary>
internal sealed class SlidePresenter : Window
{
    private readonly IReadOnlyList<AudiencePage> _pages;
    private readonly DesktopAudienceSnapshot _snapshot;
    private readonly IReadOnlyDictionary<string, string?> _notes;
    private readonly ComboBox _jump = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox _screen = new() { Width = 235 };
    private readonly TextBlock _count = new() { FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _time = new() { FontSize = 23, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _timer = new() { Content = "Start timer" };
    private readonly Button _open = new() { Content = "Open audience", Classes = { "accent" } };
    private readonly Button _fullScreen = new() { Content = "Full screen" };
    private readonly Button _blackout = new() { Content = "Blackout" };
    private readonly Button _previous = new() { Content = "Previous" };
    private readonly Button _next = new() { Content = "Next" };
    private readonly TextBlock _upNext = new() { TextWrapping = TextWrapping.Wrap, FontSize = 16, MaxLines = 3, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly CheckBox _reveal = new() { Content = "Show private speaker notes" };
    private readonly TextBlock _status = new() { Classes = { "muted" }, TextWrapping = TextWrapping.Wrap };
    private readonly ScrollViewer _speaker = new();
    private readonly ScrollViewer _current = new();
    private readonly Stopwatch _clock = new();
    private SlidePresentation? _audience;
    private int _index;
    private int _rendered = -1;

    internal SlidePresenter(IReadOnlyList<AudiencePage> pages, DesktopAudienceSnapshot snapshot,
        IReadOnlyList<ArtifactPresentSpeakerSlideDto> slides, string active)
    {
        if (pages.Count == 0 || !pages.Select(p => p.Id).SequenceEqual(slides.Select(s => s.Id)))
            throw new InvalidOperationException("The presenter and audience slides do not match.");
        _notes = slides.ToDictionary(s => s.Id, s => s.NotesMarkdown, StringComparer.Ordinal);
        _pages = pages;
        _snapshot = snapshot;
        _index = Math.Max(0, pages.ToList().FindIndex(p => p.Id == active));
        Title = "Presenter view";
        Width = 980;
        Height = 680;
        MinWidth = 825;
        MinHeight = 530;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var reset = new Button { Content = "Reset" };
        var finish = new Button { Content = "End show" };
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 16 };
        var clock = Row(_time, _timer, reset);
        Grid.SetColumn(clock, 1);
        head.Children.Add(_jump);
        head.Children.Add(clock);
        var notes = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), RowSpacing = 10 };
        notes.Children.Add(_reveal);
        Grid.SetRow(_speaker, 1);
        notes.Children.Add(_speaker);
        var content = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 14 };
        var privatePanel = Panel(notes);
        Grid.SetColumn(privatePanel, 1);
        content.Children.Add(Panel(_current));
        content.Children.Add(privatePanel);
        var nav = Row(_previous, _count, _next, _blackout, _fullScreen, finish);
        var audience = Row(_screen, _open);
        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto,Auto,Auto"), RowSpacing = 14, Margin = new Thickness(20) };
        foreach (var item in new Control[] { head, content, _upNext, nav, audience, _status })
        {
            Grid.SetRow(item, layout.Children.Count);
            layout.Children.Add(item);
        }
        Content = layout;
        _jump.ItemsSource = pages.Select((page, i) => $"{i + 1}   {page.Title}").ToArray();
        _jump.SelectionChanged += (_, _) =>
        {
            if (_jump.SelectedIndex is var index && index >= 0 && index < pages.Count && index != _index)
                GoTo(index);
        };
        _previous.Click += (_, _) => Advance(-1);
        _next.Click += (_, _) => Advance(1);
        _blackout.Click += (_, _) => _audience?.ToggleBlackout();
        _fullScreen.Click += (_, _) => _audience?.ToggleFullScreen();
        _reveal.IsCheckedChanged += (_, _) => ShowNotes();
        _open.Click += (_, _) => ToggleAudience();
        _timer.Click += (_, _) =>
        {
            if (_clock.IsRunning) _clock.Stop();
            else _clock.Start();
            UpdateClock();
        };
        reset.Click += (_, _) => { _clock.Reset(); UpdateClock(); };
        finish.Click += (_, _) => Close();
        var ticker = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        ticker.Tick += (_, _) => UpdateClock();
        Opened += (_, _) =>
        {
            var displays = Screens.All.Select((display, i) =>
                $"{i + 1} · {display.DisplayName ?? "Display"} · {display.Bounds.Width}×{display.Bounds.Height}").ToArray();
            _screen.ItemsSource = new[] { "Windowed" }.Concat(displays).ToArray();
            _screen.SelectedIndex = 0;
            ticker.Start();
        };
        Closed += (_, _) =>
        {
            ticker.Stop();
            _clock.Stop();
            if (_audience is { IsVisible: true } window) window.Close();
            _speaker.Content = null;
        };
        KeyDown += (_, e) =>
        {
            if (e.Handled || _jump.IsDropDownOpen || _screen.IsDropDownOpen) return;
            e.Handled = true;
            switch (e.Key)
            {
                case Key.B: _audience?.ToggleBlackout(); break;
                case Key.PageDown or Key.Right: Advance(1); break;
                case Key.PageUp or Key.Left: Advance(-1); break;
                case Key.F11: _audience?.ToggleFullScreen(); break;
                default: e.Handled = false; break;
            }
        };
        UpdateClock();
        UpdateSlide();
    }

    private static StackPanel Row(params Control[] items)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        foreach (var item in items) row.Children.Add(item);
        return row;
    }

    private static Border Panel(Control child) => new()
    {
        Background = Brush.Parse("#1d2027"), CornerRadius = new CornerRadius(8), Padding = new Thickness(18), Child = child,
    };

    internal static string Elapsed(TimeSpan duration) => duration.TotalHours >= 1
        ? $"{(int)duration.TotalHours}:{duration.Minutes:00}:{duration.Seconds:00}"
        : $"{duration.Minutes:00}:{duration.Seconds:00}";

    private void UpdateClock()
    {
        _time.Text = Elapsed(_clock.Elapsed);
        _timer.Content = _clock.IsRunning ? "Pause timer" : _clock.ElapsedTicks > 0 ? "Resume timer" : "Start timer";
    }

    private void ToggleAudience()
    {
        if (_audience is { } current) { current.Close(); return; }
        var screen = _screen.SelectedIndex;
        var display = screen > 0 ? Screens.All.ElementAtOrDefault(screen - 1) : null;
        if (screen > 0 && display is null) { _status.Text = "Display disconnected. Choose Windowed."; return; }
        try
        {
            var audience = new SlidePresentation(_pages, _snapshot, _pages[_index].Id);
            _audience = audience;
            audience.Changed += UpdateSlide;
            audience.Closed += (_, _) =>
            {
                audience.Changed -= UpdateSlide;
                _audience = null;
                _reveal.IsChecked = false;
                UpdateSlide();
            };
            if (display is not null)
            {
                audience.WindowStartupLocation = WindowStartupLocation.Manual;
                audience.Position = display.WorkingArea.TopLeft;
            }
            audience.Show(this);
            if (display is not null) audience.ToggleFullScreen();
            if (_clock.ElapsedTicks == 0) _clock.Start();
            UpdateSlide();
        }
        catch (Exception)
        {
            _audience?.Close();
            _audience = null;
            UpdateSlide();
            _status.Text = "Could not open the audience window on that display.";
        }
    }

    private void GoTo(int page)
    {
        if (_audience is { } window) window.ShowPage(page);
        else { _index = page; UpdateSlide(); }
    }

    private void Advance(int direction)
    {
        if (_audience is { } window) window.Advance(direction);
        else GoTo(Math.Clamp(_index + direction, 0, _pages.Count - 1));
    }

    private void UpdateSlide()
    {
        if (_audience is { } current) _index = current.Page;
        _jump.SelectedIndex = _index;
        _count.Text = _audience?.PositionLabel ?? $"{_index + 1} / {_pages.Count}";
        _previous.IsEnabled = _audience?.CanGoBack ?? _index > 0;
        _next.IsEnabled = _audience?.CanGoForward ?? _index + 1 < _pages.Count;
        _fullScreen.IsEnabled = _blackout.IsEnabled = _audience is not null;
        _blackout.Content = _audience?.Blackout == true ? "Restore" : "Blackout";
        _screen.IsEnabled = _audience is null;
        _open.Content = _audience is null ? "Open audience" : "Close audience";
        _status.Text = _audience is null
            ? "Choose an audience display. Share only the Presentation window. Check your display setup before revealing notes."
            : _audience.Blackout ? "Audience screen is blank. Press B to restore." : "Presenting · Left / Right to navigate · B for blackout · F11 for full screen";
        if (_rendered == _index) return;
        _rendered = _index;
        _upNext.Text = _index + 1 < _pages.Count ? $"Next    {_pages[_index + 1].Title}" : "End of deck";
        var body = new StackPanel { Spacing = 12 };
        foreach (var block in _pages[_index].ReadBlocks())
        {
            var title = block.Kind is "h1" or "h2" or "h3";
            body.Children.Add(new TextBlock
            {
                Text = (block.Step > 0 ? $"[{block.Step}] " : "") + (block.Kind == "li" ? "•  " : "") + block.Text,
                TextWrapping = TextWrapping.Wrap, FontSize = title ? 23 : 15,
                FontWeight = title ? FontWeight.SemiBold : FontWeight.Normal,
            });
        }
        _current.Content = body;
        _current.ScrollToHome();
        ShowNotes();
    }

    private void ShowNotes()
    {
        var raw = _notes[_pages[_index].Id];
        _speaker.Content = new TextBlock
        {
            Text = _reveal.IsChecked != true ? "Notes hidden" : string.IsNullOrWhiteSpace(raw) ? "No notes on this slide." : raw,
            TextWrapping = TextWrapping.Wrap, FontSize = 17,
        };
        _speaker.ScrollToHome();
    }
}
