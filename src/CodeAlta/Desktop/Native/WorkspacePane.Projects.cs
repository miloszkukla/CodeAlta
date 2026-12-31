using Avalonia.Interactivity;

namespace CodeAlta.Desktop.Native;

internal sealed partial class WorkspacePane
{
    private void ProjectsClick(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        var pane = _window.Active;
        var session = pane._current?.Session;
        var projects = new NativeProjects(_host, _epoch, Services.Work(_window.SpaceId).WorkItems, session);
        var selected = await projects.ShowAsync(_window, pane._current?.Project?.Id);
        await ReloadAsync();
        if (session is not null && pane._current is { Session: { } latest } tab && latest.Id == session.Id &&
            latest.WorkingDirectory != session.WorkingDirectory)
        {
            pane.ShowChat();
            pane.UpdateComposer(tab);
        }
        if (selected is null) return;
        var project = _workspace.Projects.FirstOrDefault(p => p.Id == selected)
            ?? throw new InvalidOperationException("The selected project is no longer available.");
        _window.Active.Open(project, null, newDraft: true, space: _window.SpaceId);
    });
}
