using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using CodeAlta.Core.IO;

namespace CodeAlta.Desktop.Native;

// Only catalog references are durable. Never serialize SessionTab, which also owns prompts, attachments and pending work.
internal sealed record SavedTab(string? ProjectId, string? SessionId, string? SpaceId);
internal sealed record SavedPane(int Active, SavedTab[] Tabs);
internal sealed record SavedWindow(string? Name, int Color, string? SpaceId, int X, int Y, double Width, double Height,
    bool Maximized, bool SideBySide, double Ratio, bool SecondActive, SavedPane First, SavedPane? Second);
internal sealed record NativeLayout(int Version, SavedWindow[] Windows)
{
    internal const int MaximumWindows = 16;
    internal const int MaximumTabs = 64;
    internal const string FileName = "avalonia-layout.json";

    internal static NativeLayout? Read(string root)
    {
        try
        {
            var path = Path.Combine(root, FileName);
            if (new FileInfo(path) is not { Exists: true, Length: <= 1048576 }) return null;
            var layout = JsonSerializer.Deserialize(File.ReadAllBytes(path), LayoutJson.Default.NativeLayout);
            return layout is { Version: 1, Windows.Length: > 0 and <= MaximumWindows } &&
                layout.Windows.All(w => w is { Width: >= 1 and <= 32768, Height: >= 1 and <= 32768 } &&
                    Valid(w.First) && (w.Second is null || Valid(w.Second))) ? layout : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }

        static bool Valid(SavedPane? pane) => pane is { Tabs.Length: <= MaximumTabs } && pane.Tabs.All(tab => tab is not null);
    }

    internal void Write(string root)
    {
        Directory.CreateDirectory(root);
        SafeFile.WriteAllBytes(Path.Combine(root, FileName), JsonSerializer.SerializeToUtf8Bytes(this, LayoutJson.Default.NativeLayout));
    }
}

[JsonSerializable(typeof(NativeLayout))]
internal sealed partial class LayoutJson : JsonSerializerContext;

internal sealed partial class NativeWindow
{
    private bool _layoutReady;
    private string? _name;
    private int _color;
    internal static readonly string[] Colors = ["Default", "Blue", "Green", "Gold", "Rose", "Lilac"];
    private static readonly string[] Tints = ["#E1E7F0", "#78ACFF", "#75CDB1", "#FFD589", "#FF9DA5", "#C6AAFF"];

    internal async Task EditAsync()
    {
        var name = new TextBox { Text = _name, PlaceholderText = "Window name", MaxLength = 48 };
        var color = new ComboBox { ItemsSource = Colors, SelectedIndex = _color, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
        var fields = new StackPanel { Spacing = 10, Children = { name, color } };
        if (await LibraryWindow.AskAsync(this, "Window name and color", fields, "Apply"))
            Customize(name.Text, color.SelectedIndex);
    }

    internal void Customize(string? name, int color)
    {
        _name = string.IsNullOrWhiteSpace(name) || name.Length > 48 || name.Any(char.IsControl) ? null : name.Trim();
        _color = color >= 0 && color < Colors.Length ? color : 0;
        Title = _name is null ? "CodeAlta" : $"{_name} · CodeAlta";
        MainPane.SetWindowName(_name ?? "CodeAlta", Tints[_color]);
    }

    private SavedWindow Snapshot()
    {
        var side = _layout.ColumnDefinitions.Count == 3;
        var first = side ? MainPane.Bounds.Width : MainPane.Bounds.Height;
        var total = side ? _layout.Bounds.Width : _layout.Bounds.Height;
        return new(_name, _color, SpaceId, Position.X, Position.Y, Width, Height,
            WindowState == WindowState.Maximized, side, total > 5 ? first / (total - 5) : .5,
            Active == Secondary, MainPane.Snapshot(), Secondary?.Snapshot());
    }

    private void SaveLayout()
    {
        try
        {
            new NativeLayout(1, [.. _windows.Take(NativeLayout.MaximumWindows).Select(w => w.Snapshot())])
                .Write(_host!.CatalogOptions.StateRoot);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            DesktopLogging.ReportFailure(e, "Could not save the Avalonia window layout.");
        }
    }

    internal void RestoreLayout(IReadOnlyDictionary<string, string> spaces)
    {
        if (_layoutReady) return;
        _layoutReady = true;
        if (NativeLayout.Read(_host!.CatalogOptions.StateRoot) is not { } layout) return;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < layout.Windows.Length; i++)
        {
            var state = layout.Windows[i];
            var window = i == 0 ? this : new NativeWindow(_options, this);
            window.SpaceId = i == 0 && Services?.InitialSpaceId is { } initial ? initial :
                state.SpaceId is { } id && spaces.ContainsKey(id) ? id : null;
            window.Customize(state.Name, state.Color);
            if (i != 0) window.Show();
            window.MainPane.RestorePane(state.First, seen, spaces);
            if (state.Second is { } second)
            {
                var other = window.OtherPane(window.MainPane, state.SideBySide);
                var ratio = Math.Clamp(state.Ratio, .1, .9);
                if (state.SideBySide)
                {
                    window._layout.ColumnDefinitions[0].Width = new GridLength(ratio, GridUnitType.Star);
                    window._layout.ColumnDefinitions[2].Width = new GridLength(1 - ratio, GridUnitType.Star);
                }
                else
                {
                    window._layout.RowDefinitions[0].Height = new GridLength(ratio, GridUnitType.Star);
                    window._layout.RowDefinitions[2].Height = new GridLength(1 - ratio, GridUnitType.Star);
                }
                other.RestorePane(second, seen, spaces);
                if (!state.SecondActive) window.MainPane.Refocus();
            }
            window.Place(state);
        }
        Activate();
        Services?.Canvases.Focus(SpaceId);
        Active.Refocus();
    }

    private void Place(SavedWindow state)
    {
        var point = new PixelPoint(state.X, state.Y);
        var screen = Screens.ScreenFromPoint(point) ?? Screens.Primary;
        if (screen is null || screen.WorkingArea is not { Width: > 0, Height: > 0 } area) return;
        var scale = screen.Scaling;
        Width = Math.Max(MinWidth, Math.Min(state.Width, area.Width / scale));
        Height = Math.Max(MinHeight, Math.Min(state.Height, area.Height / scale));
        Position = new PixelPoint(Math.Clamp(point.X, area.X, Math.Max(area.X, area.Right - (int)(Width * scale))),
            Math.Clamp(point.Y, area.Y, Math.Max(area.Y, area.Bottom - (int)(Height * scale))));
        if (state.Maximized) WindowState = WindowState.Maximized;
    }
}

internal sealed partial class WorkspacePane
{
    private void EditWindow(object? sender, RoutedEventArgs e) => _ = RunAsync(_window.EditAsync);
    internal void SetWindowName(string name, string color)
    {
        WindowName.Text = name;
        WindowName.Foreground = Brush.Parse(color);
        ToolTip.SetTip(WindowName, name);
    }

    internal SavedPane Snapshot()
    {
        var start = Math.Max(0, _tabs.IndexOf(_current!) - NativeLayout.MaximumTabs + 1);
        return new(_tabs.IndexOf(_current!) - start, [.. _tabs.Skip(start).Take(NativeLayout.MaximumTabs)
            .Select(t => new SavedTab(t.Project?.Id, t.Session?.Id, t.SpaceId))]);
    }

    internal void Refocus()
    {
        _window.Active = this;
        _window.MainPane.RebuildExplorer();
        Prompt.Focus();
    }

    internal void RestorePane(SavedPane pane, HashSet<string> seen, IReadOnlyDictionary<string, string> spaces)
    {
        Profile.Text = _window.SpaceId is { } id && spaces.TryGetValue(id, out var label) ? label :
            _options.Developer ? "Developer" : _options.Profile is null ? "Local" : "Profile";
        SessionTab? selected = null;
        for (var i = 0; i < pane.Tabs.Length; i++)
        {
            var tab = pane.Tabs[i];
            var project = _workspace.Projects.FirstOrDefault(p => p.Id == tab.ProjectId);
            if (project is null && tab.ProjectId is not null) continue;
            var session = _workspace.Sessions.FirstOrDefault(s => s.Id == tab.SessionId && s.ProjectId == tab.ProjectId);
            if (tab.SessionId is { } key && (session is null || !seen.Add(key))) continue;
            var space = tab.SpaceId is { } sid && spaces.ContainsKey(sid) && (project is null || project.Spaces.Contains(sid)) ? sid : null;
            var restored = new SessionTab(project, session) { SpaceId = space };
            _tabs.Add(restored);
            if (i == pane.Active) selected = restored;
        }
        if (_tabs.Count == 0) Open(null, null);
        else Select(selected ?? _tabs[0]);
    }
}
