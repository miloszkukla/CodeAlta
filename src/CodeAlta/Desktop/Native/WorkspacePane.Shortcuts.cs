using Avalonia.Interactivity;

namespace CodeAlta.Desktop.Native;

internal sealed partial class WorkspacePane
{
    internal bool Ready => Shell.IsVisible;
    internal void RefreshWorkspace() => _ = RunAsync(ReloadAsync);

    internal bool InvokeShortcut(string? key)
    {
        if (_current is not { } tab || !Ready || Tools.IsTerminalFocused) return false;
        switch (key)
        {
            case "Enter" when Prompt.IsFocused && Send.IsEnabled: SendClick(this, new RoutedEventArgs()); break;
            case "Escape" when Tools.IsVisible: ShowChat(); break;
            case "Escape" when FindBar.IsVisible: EndFind(this, new RoutedEventArgs()); break;
            case "Control+P": _window.MainPane.Search.Focus(); break;
            case "Control+F" when tab.Session is not null && !Tools.IsVisible: FindMessages(this, new RoutedEventArgs()); break;
            case "Control+N": Open(tab.Project, null, newDraft: true); break;
            case "Control+Tab": Select(_tabs[(_tabs.IndexOf(tab) + 1) % _tabs.Count]); break;
            default: return false;
        }
        return true;
    }
}
