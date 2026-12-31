using Avalonia.Input;
using Avalonia.Input.Platform;
using CodeAlta.Browser.Drivers;
using CodeAlta.Browser.Drivers.Cdp;
using CodeAlta.Browser.Tools;

namespace CodeAlta.Desktop.Native;

internal sealed partial class NativeBrowserWindow
{
    private BrowserPoint? _press;
    private int _clicks;
    private bool _moving;

    private BrowserPoint? PointOf(PointerEventArgs e)
    {
        if (_page is null || !CurrentFrame(_page) || _size.Width <= 0 || _size.Height <= 0) return null;
        var pos = e.GetPosition(Viewport);
        return BrowserPoint.OfPage(_page.MainFrame, pos.X * _size.Width / Viewport.Bounds.Width, pos.Y * _size.Height / Viewport.Bounds.Height);
    }

    private void Press(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(Viewport).Properties.IsLeftButtonPressed) return;
        Viewport.Focus();
        _press = PointOf(e);
        _clicks = Math.Clamp(e.ClickCount, 1, 3);
        e.Pointer.Capture(Viewport);
        e.Handled = true;
    }

    private void Release(object? sender, PointerReleasedEventArgs e)
    {
        var start = _press;
        _press = null;
        e.Pointer.Capture(null);
        if (start is null || PointOf(e) is not { } end) return;
        var count = _clicks;
        _ = RunAsync((p, t) => Math.Abs(start.X - end.X) + Math.Abs(start.Y - end.Y) > 5
            ? p.DragAsync(start, end, t) : p.ClickAsync(end, count, t), input: true);
        e.Handled = true;
    }

    private async void MovePointer(object? sender, PointerEventArgs e)
    {
        if (_moving || _press is not null || PointOf(e) is not { } pos) return;
        _moving = true;
        try { await RunAsync((p, t) => p.MouseMoveAsync(pos, t)); }
        finally { _moving = false; }
    }

    private void Wheel(object? sender, PointerWheelEventArgs e)
    {
        if (PointOf(e) is not { } pos) return;
        var delta = e.Delta;
        _ = RunAsync((p, t) => ((CdpPage)p).WheelAsync(pos, -80 * delta.X, -80 * delta.Y, t), input: true);
        e.Handled = true;
    }

    private void Shortcut(object? sender, KeyEventArgs e)
    {
        if (!Navigation.IsEnabled) return;
        if (e.Key == Key.F5) Reload(sender, e);
        else if (e.KeyModifiers.HasFlag(OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control))
        {
            switch (e.Key)
            {
                case Key.L: Location.Focus(); Location.SelectAll(); break;
                case Key.T: NewPage(sender, e); break;
                case Key.Tab when _pages.Length > 1:
                    var step = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1;
                    Pages.SelectedIndex = (Pages.SelectedIndex + step + _pages.Length) % _pages.Length;
                    break;
                case Key.V when Viewport.IsFocused && Clipboard is { } clipboard:
                    _ = RunAsync(async (page, token) =>
                    {
                        var generation = _frameGeneration;
                        var text = await clipboard.TryGetTextAsync();
                        if (!string.IsNullOrEmpty(text) && _frameGeneration == generation && CurrentFrame(page) && Viewport.IsFocused)
                            await page.InsertTextAsync(text, token);
                    }, input: true);
                    break;
                case Key.W: ClosePage(sender, e); break;
                case Key.R: Reload(sender, e); break;
                default: return;
            }
        }
        else if (e.KeyModifiers == KeyModifiers.Alt && e.Key == Key.Left) Back(sender, e);
        else if (e.KeyModifiers == KeyModifiers.Alt && e.Key == Key.Right) Forward(sender, e);
        else return;
        e.Handled = true;
    }

    private void PageKey(object? sender, KeyEventArgs e)
    {
        var mods = e.KeyModifiers;
        var name = e.Key switch
        {
            Key.Up or Key.Down or Key.Left or Key.Right => $"Arrow{e.Key}",
            Key.Back => "Backspace",
            Key.Enter => "Enter",
            Key.Escape or Key.Delete or Key.Tab or Key.PageUp or Key.PageDown or Key.Home or Key.End => e.Key.ToString(),
            >= Key.A and <= Key.Z when (mods & ~KeyModifiers.Shift) != 0 => e.Key.ToString().ToLowerInvariant(),
            _ => null,
        };
        if (name is null || !BrowserKeys.IsKnown(name)) return;
        var key = BrowserKeys.Resolve(name);
        var modifiers = (mods.HasFlag(KeyModifiers.Alt) ? 1 : 0) | (mods.HasFlag(KeyModifiers.Control) ? 2 : 0)
            | (mods.HasFlag(KeyModifiers.Meta) ? 4 : 0) | (mods.HasFlag(KeyModifiers.Shift) ? 8 : 0);
        _ = RunAsync(async (page, token) =>
        {
            await page.KeyAsync(key, true, modifiers, token);
            await page.KeyAsync(key, false, modifiers, token);
        }, input: true);
        e.Handled = true;
    }

    private void TypeText(object? sender, TextInputEventArgs e)
    {
        if (e.Text is not { Length: > 0 } text || text.Any(char.IsControl)) return;
        _ = RunAsync((p, t) => p.InsertTextAsync(text, t), input: true);
        e.Handled = true;
    }
}
