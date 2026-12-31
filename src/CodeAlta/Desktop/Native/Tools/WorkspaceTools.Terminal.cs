using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using CodeAlta.Desktop.Terminals;

namespace CodeAlta.Desktop.Native;

internal sealed partial class WorkspaceTools
{
    private sealed record ShellChoice(string Id, string Title)
    {
        public override string ToString() => Title;
    }

    private readonly Dictionary<string, string> _shellScopes = [];
    private readonly DispatcherTimer _refreshShell = new() { Interval = TimeSpan.FromMilliseconds(80) };
    private DesktopTerminal? _currentShell;
    private long _position = -1;

    private void InitializeTerminal()
    {
        StartShell.Click += async (_, _) =>
        {
            var scope = _fileScope;
            StartShell.IsEnabled = false;
            try
            {
                var response = await _shells.CreateAsync(new(_epoch, _projectId, null, null, null, null, Checkout: _worktree), _lifetime.Token);
                if (response.Terminal is { } terminal) _shellScopes[terminal.Id] = scope;
                if (scope != _fileScope || Tools.SelectedIndex != 2 || _lifetime.IsCancellationRequested) return;
                if (response.Terminal is null) { ShellStatus.Text = $"Cannot start terminal ({response.Status})."; return; }
                ShowShells(response.Terminal.Id);
            }
            catch (Exception) { ShellStatus.Text = "Could not start a terminal in this project."; }
            finally { StartShell.IsEnabled = true; }
        };
        Shells.SelectionChanged += (_, _) =>
        {
            _currentShell = _terminals?.Find((Shells.SelectedItem as ShellChoice)?.Id);
            _position = -1;
            ConsoleText.Text = null;
            Interrupt.IsEnabled = EndShell.IsEnabled = _currentShell is not null;
            if (_currentShell is null) return;
            ResizeShell();
            RefreshScreen();
            ConsoleText.Focus();
        };
        Interrupt.Click += (_, _) => _currentShell?.Write("\x03");
        EndShell.Click += (_, _) =>
        {
            _currentShell?.Close();
            ShowShells();
        };
        ConsoleText.SizeChanged += (_, _) => ResizeShell();
        ConsoleText.AddHandler(KeyDownEvent, OnTerminalKey, RoutingStrategies.Tunnel);
        ConsoleText.AddHandler(TextInputEvent, (_, e) =>
        {
            if (_currentShell is null || string.IsNullOrEmpty(e.Text) || !PrintableText(e.Text)) return;
            e.Handled = _currentShell.Write(e.Text);
        }, RoutingStrategies.Tunnel);
        _refreshShell.Tick += (_, _) =>
        {
            if (!IsEffectivelyVisible) { _refreshShell.Stop(); return; }
            RefreshScreen();
        };
    }

    private void ShowShells(string? selected = null)
    {
        selected ??= _currentShell?.Id;
        var available = _terminals!.List()
            .Where(item => item.ProjectId == _projectId && _shellScopes.GetValueOrDefault(item.Id) == _fileScope
                && _terminals.Find(item.Id) is { Closing: false } terminal && (item.Running || terminal.FailedToStart))
            .Select(item => new ShellChoice(item.Id, $"{item.ProfileName}   {item.ProcessId}   {item.Folder}"))
            .ToArray();
        ShellStatus.Text = "Type directly in the terminal. Use Ctrl+C to interrupt and Shift+Tab to move focus.";
        Shells.ItemsSource = available;
        Shells.SelectedItem = available.FirstOrDefault(item => item.Id == selected) ?? available.FirstOrDefault();
        if (available.Length > 0) _refreshShell.Start();
        else _refreshShell.Stop();
    }

    private void ResizeShell()
    {
        if (_currentShell is null || ConsoleText.Bounds.Width < 80) return;
        _currentShell.Resize(Math.Max(10, (int)((ConsoleText.Bounds.Width - 40) / (ConsoleText.FontSize * .61))),
            Math.Max(5, (int)((ConsoleText.Bounds.Height - 30) / (ConsoleText.FontSize * 1.35))));
        _position = -1;
    }

    private void RefreshScreen()
    {
        if (_currentShell is not { } shell) return;
        if (shell.Ended.IsCompleted && !shell.FailedToStart) { ShowShells(); return; }
        if (_position == shell.End) return;
        _position = shell.End;
        // The PTY already interprets escape sequences. Render its text, never raw shell output.
        var screen = shell.ReadScreen();
        var rows = screen.Alternate ? screen.Rows : shell.ReadLines(500);
        var text = string.Join('\n', rows);
        ConsoleText.Text = text;
        ConsoleText.CaretIndex = text.Length;
        if (shell.FailedToStart) ShellStatus.Text = "The shell failed to start.";
    }

    private async void OnTerminalKey(object? sender, KeyEventArgs e)
    {
        if (_currentShell is not { } shell) return;
        var modified = !e.KeyModifiers.HasFlag(KeyModifiers.Alt)
            && (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta));
        if (e.Key == Key.C && modified && ConsoleText.SelectionStart != ConsoleText.SelectionEnd)
        {
            e.Handled = true;
            ConsoleText.Copy();
            return;
        }
        if (e.Key == Key.V && modified)
        {
            e.Handled = true;
            try
            {
                if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
                var text = await clipboard.TryGetTextAsync();
                if (string.IsNullOrEmpty(text) || !IsTerminalFocused || !IsEffectivelyVisible || shell != _currentShell) return;
                // A paste cannot send Enter, escape sequences or other control keys.
                if (!PrintableText(text)) { ShellStatus.Text = "Paste a single line without control characters."; return; }
                shell.Write(text);
            }
            catch (Exception) { ShellStatus.Text = "Could not read the clipboard."; }
            return;
        }
        var name = ShellKey(e.Key, e.KeyModifiers);
        if (name is null) return;
        if (shell.Keyboard(null, [name], false, out _) is { } encoded)
        {
            e.Handled = true;
            shell.Write(encoded);
        }
    }

    internal static bool PrintableText(string text) => !text.Any(char.IsControl);

    // Printable characters arrive via TextInput, including composed characters and non-US layouts.
    internal static string? ShellKey(Key key, KeyModifiers modifiers)
    {
        var control = modifiers.HasFlag(KeyModifiers.Control);
        var shift = modifiers.HasFlag(KeyModifiers.Shift);
        if (key == Key.Tab && modifiers != KeyModifiers.None) return null;
        if (modifiers.HasFlag(KeyModifiers.Meta)) return null;
        var name = key switch
        {
            Key.Back => "backspace",
            Key.PageUp => "pageup",
            Key.PageDown => "pagedown",
            Key.Enter or Key.Tab or Key.Escape or Key.Delete or Key.Up or Key.Down or Key.Left or Key.Right
                or Key.Home or Key.End or Key.Insert => key.ToString(),
            >= Key.F1 and <= Key.F12 => key.ToString(),
            // AltGr maps to Control+Alt on some keyboard layouts. It produces ordinary text.
            >= Key.A and <= Key.Z when control && !modifiers.HasFlag(KeyModifiers.Alt) => key.ToString(),
            _ => null,
        };
        if (name is null) return null;
        return (control ? "ctrl+" : "") + (shift ? "shift+" : "") + (modifiers.HasFlag(KeyModifiers.Alt) ? "alt+" : "") + name;
    }
}
