using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace CodeAlta.Desktop.Native;

internal sealed partial class WorkspacePane
{
    internal Task<bool> ConfirmAsync(string title, string message, string action) =>
        DialogAsync(title, new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, action);

    private Task<bool> DialogAsync(string title, Control content, string? action)
    {
        var dialog = new Window
        {
            Title = title,
            Width = action is null ? 660 : 450,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = action is null ? "Close" : "Cancel", IsCancel = true };
        cancel.Click += (_, _) => dialog.Close(false);
        buttons.Children.Add(cancel);
        if (action is not null)
        {
            var confirm = new Button { Content = action, Classes = { "accent" }, IsDefault = content is TextBox };
            confirm.Click += (_, _) => dialog.Close(true);
            buttons.Children.Add(confirm);
        }
        dialog.Content = new StackPanel { Margin = new Thickness(20), Spacing = 18, Children = { content, buttons } };
        if (content is TextBox input) dialog.Opened += (_, _) => { input.Focus(); input.SelectAll(); };
        return dialog.ShowDialog<bool>(_window);
    }

    private void RenameSession(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        if (_current?.Session is not { } session) return;
        var title = new TextBox { Text = session.Title, MaxLength = 256 };
        if (!await DialogAsync("Rename session", title, "Rename") || string.IsNullOrWhiteSpace(title.Text)) return;
        await _sessions.RenameAsync(session.Id, title.Text, _lifetime.Token);
        await ReloadAsync();
    });

    private void ArchiveSession(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        if (_current is not { Session: { } session } tab) return;
        SavePrompt();
        if (tab.NeedsConfirmation)
        {
            ShowError("Finish the turn and clear any unsent prompt before archiving.");
            return;
        }
        if (!await ConfirmAsync("Archive session?", $"Hide “{session.Title}” from the session list? You can restore it from Workspace → Archived sessions.", "Archive")) return;
        tab.Archiving = true;
        UpdateComposer(tab);
        try
        {
            await _sessions.ArchiveAsync(session.Id, _lifetime.Token);
            RemoveTab(tab);
            await ReloadAsync();
        }
        finally
        {
            tab.Archiving = false;
            if (_current == tab) UpdateComposer(tab);
        }
    });

    private void ShowNotes(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        if (_current?.Session is not { } session) return;
        var notes = await _host.WorkspaceReads.ReadNotesMarkdownAsync(session.Id, _lifetime.Token);
        if (_current?.Session?.Id != session.Id) return;
        await DialogAsync("Session notes", new ScrollViewer
        {
            MaxHeight = 430, Content = NativeMarkdown.Render(string.IsNullOrWhiteSpace(notes) ? "No notes yet." : notes),
        }, null);
    });
}
