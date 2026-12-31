using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace CodeAlta.Desktop.Native;

internal sealed record LibraryAction(string Title, Func<LibraryWindow, Task> Run);
internal sealed record LibraryEntry(string Title, string Subtitle, Func<CancellationToken, Task<string>> Read, params LibraryAction[] Actions);

/// <summary>Shared master/detail view for the desktop's catalogs. Each selection owns its outstanding read.</summary>
internal sealed partial class LibraryWindow : Window
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Func<CancellationToken, Task<IReadOnlyList<LibraryEntry>>> _load;
    private readonly string _empty;
    private IReadOnlyList<LibraryEntry> _entries = [];
    private CancellationTokenSource? _read;
    private bool _changing;
    internal CancellationToken Token => _stop.Token;

    internal LibraryWindow(string title, string empty, Func<CancellationToken, Task<IReadOnlyList<LibraryEntry>>> load)
    {
        InitializeComponent();
        Heading.Text = Title = title;
        _empty = empty;
        _load = load;
        Query.TextChanged += (_, _) => Filter();
        Rows.SelectionChanged += (_, _) => _ = SelectAsync();
        Refresh.Click += (_, _) => _ = RunAsync(LoadAsync);
        Dismiss.Click += (_, _) => Close();
        Opened += (_, _) => _ = RunAsync(LoadAsync);
        Closing += (_, args) =>
        {
            if (_changing && args.CloseReason == WindowCloseReason.WindowClosing) args.Cancel = true;
        };
        Closed += (_, _) => _stop.Cancel();
    }

    internal void Retitle(string title)
    {
        Heading.Text = Title = title;
        Query.Text = "";
    }

    internal void Command(string name, Func<LibraryWindow, Task> run) => Add(Commands, new(name, run));

    private void Add(Panel target, LibraryAction action)
    {
        var button = new Button { Content = action.Title, Margin = new Thickness(0, 3, 6, 3) };
        button.Click += (_, _) => _ = RunAsync(async () =>
        {
            await action.Run(this);
            if (!_stop.IsCancellationRequested) await LoadAsync();
        });
        target.Children.Add(button);
    }

    private async Task RunAsync(Func<Task> run)
    {
        if (_changing) return;
        _changing = true;
        Refresh.IsEnabled = Commands.IsEnabled = Actions.IsEnabled = Rows.IsEnabled = Query.IsEnabled = false;
        try { await run(); }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex) { Notice.Text = ex is InvalidOperationException or ArgumentException ? ex.Message : "The operation failed. Refresh and try again."; }
        finally
        {
            _changing = false;
            Refresh.IsEnabled = Commands.IsEnabled = Actions.IsEnabled = Rows.IsEnabled = Query.IsEnabled = true;
        }
    }

    internal void Finish(string? sessionId = null)
    {
        _changing = false;
        Close(sessionId);
    }

    private async Task LoadAsync()
    {
        Notice.Text = "Loading…";
        _entries = await _load(Token);
        if (!Token.IsCancellationRequested) Filter();
    }

    private void Filter()
    {
        var previous = Rows.SelectedItem as LibraryEntry;
        var query = Query.Text?.Trim() ?? "";
        var rows = _entries.Where(e => e.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            e.Subtitle.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        Rows.ItemsSource = rows;
        var matches = rows.Where(e => e.Title == previous?.Title).ToArray();
        Rows.SelectedItem = matches.Length == 1 ? matches[0]
            : matches.FirstOrDefault(e => e.Subtitle == previous?.Subtitle) ?? rows.FirstOrDefault();
        Notice.Text = rows.Length == 0 ? query == "" ? _empty : "No results" : $"{rows.Length} shown";
        if (rows.Length == 0) _ = SelectAsync();
    }

    private async Task SelectAsync()
    {
        _read?.Cancel();
        Actions.Children.Clear();
        Detail.Content = null;
        if (Rows.SelectedItem is not LibraryEntry item)
        {
            ItemTitle.Text = "";
            return;
        }
        foreach (var action in item.Actions) Add(Actions, action);
        ItemTitle.Text = item.Title;
        Detail.ScrollToHome();
        using var read = _read = CancellationTokenSource.CreateLinkedTokenSource(Token);
        try
        {
            Detail.Content = new TextBlock { Text = "Loading…" };
            var markdown = await item.Read(read.Token);
            if (!read.IsCancellationRequested) Detail.Content = NativeMarkdown.Render(markdown);
        }
        catch (OperationCanceledException) when (read.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!read.IsCancellationRequested)
                Detail.Content = new TextBlock { Text = ex is InvalidOperationException ? ex.Message : "Could not read the selection.", TextWrapping = TextWrapping.Wrap };
        }
        finally { if (_read == read) _read = null; }
    }

    internal static async Task<bool> AskAsync(Window owner, string title, Control content, string label)
    {
        var dialog = new Window
        {
            Title = title, Width = 470, CanResize = false, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var ok = new Button { Content = label, Classes = { "accent" } };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        ok.Click += (_, _) => dialog.Close(true);
        cancel.Click += (_, _) => dialog.Close(false);
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 16,
            Children = { content, new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                Spacing = 8, Children = { cancel, ok } } },
        };
        if (content is TextBox box) dialog.Opened += (_, _) => { box.Focus(); box.SelectAll(); };
        return await dialog.ShowDialog<bool>(owner);
    }

    internal Task<bool> ConfirmAsync(string text, string label) =>
        AskAsync(this, Title ?? "CodeAlta", new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, label);
}
