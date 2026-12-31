using Avalonia.Interactivity;

namespace CodeAlta.Desktop.Native;

internal sealed partial class WorkspacePane
{
    internal IEnumerable<string> SessionIds => _tabs.Where(t => t.Session is not null).Select(t => t.Session!.Id);
    internal bool CanMoveCurrentTab => _current is { HasActiveWork: false };

    private bool CanTransfer(SessionTab tab)
    {
        if (!tab.HasActiveWork) return true;
        ShowError("Wait for the current operation to finish before moving this tab.");
        return false;
    }

    internal bool CanCloseDetachedPane()
    {
        if (!_tabs.Any(t => t.HasActiveWork)) return true;
        ShowError("Finish or stop active sessions and answer open requests before closing this window.");
        return false;
    }

    internal bool CanMerge
    {
        get
        {
            if (_remoteWindow?.HasUnsavedChanges != true && !Tools.HasUnsavedChanges && !Tools.HasRunningTerminals) return _tabs.All(CanTransfer);
            ShowError("Save your edits and close this pane’s terminals before merging.");
            return false;
        }
    }

    private void MoveLeft(object? sender, RoutedEventArgs e) => Move(-1);
    private void MoveRight(object? sender, RoutedEventArgs e) => Move(1);
    private void Move(int direction)
    {
        if (_current is not { } tab || _tabs.Count <= 1) return;
        var index = (_tabs.IndexOf(tab) + _tabs.Count + direction) % _tabs.Count;
        _tabs.Remove(tab);
        _tabs.Insert(index, tab);
        RebuildTabs();
    }

    private void NewWindow(object? sender, RoutedEventArgs e) => _window.NewWorkspace().Open(_current?.Project, null);
    private void Detach(object? sender, RoutedEventArgs e)
    {
        if (_current is { } tab && CanTransfer(tab)) Transfer(tab, _window.NewWorkspace());
    }
    private void ReturnTab(object? sender, RoutedEventArgs e)
    {
        if (_window.MainWindow != _window && _current is { } tab && CanTransfer(tab)) Transfer(tab, _window.MainWindow.Active);
    }
    private void SplitRight(object? sender, RoutedEventArgs e) => Split(true);
    private void SplitDown(object? sender, RoutedEventArgs e) => Split(false);
    private void MoveAcross(object? sender, RoutedEventArgs e) => Split(null);
    private void Merge(object? sender, RoutedEventArgs e) => _ = RunAsync(_window.MergeAsync);

    internal void Split(bool? sideBySide)
    {
        if (_current is not { } tab) return;
        if (sideBySide.HasValue && _window.Secondary is not null)
        {
            _window.OtherPane(this, sideBySide).Prompt.Focus();
            return;
        }
        if (CanTransfer(tab)) Transfer(tab, _window.OtherPane(this, sideBySide));
    }

    private void Transfer(SessionTab tab, WorkspacePane to)
    {
        SavePrompt();
        RemoveTab(tab, moving: true);
        to._tabs.Add(tab);
        to._window.Activate();
        to.Select(tab);
    }

    internal void TransferAll(WorkspacePane to)
    {
        SavePrompt();
        foreach (var tab in _tabs)
        {
            tab.Cancel();
            to._tabs.Add(tab);
        }
        _tabs.Clear();
        if (_current is { } active) to.Select(active);
    }
}
