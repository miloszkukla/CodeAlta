using Avalonia.Interactivity;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Desktop.Native;

internal sealed partial class WorkspacePane
{
    private void SessionActionsClick(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        if (_current is not { Session: { } session, Sending: false, Archiving: false } tab) return;
        SavePrompt();
        var descriptor = await _sessions.GetSessionAsync(session.Id, _lifetime.Token);
        if (!_tabs.Contains(tab)) return;
        var dialog = new SessionActionsWindow(_host, _epoch, descriptor, tab.Prepared, tab.Model, text =>
        {
            tab.Prompt = string.IsNullOrWhiteSpace(tab.Prompt) ? text : tab.Prompt + "\n" + text;
            if (_current == tab) Prompt.Text = tab.Prompt;
        });
        var result = await dialog.ShowDialog<OwnedSessionSelection?>(_window);
        if (!_tabs.Contains(tab)) return;
        if (result is not null || dialog.ResetSelection)
        {
            tab.Prepared = result;
            tab.Model = result?.ModelId ?? session.Model;
            if (_current == tab) Model.Text = tab.Model;
        }
        if (dialog.Compacted) Watch(tab);
        if (_current == tab)
        {
            UpdateComposer(tab);
            Prompt.Focus();
        }
    });
}
