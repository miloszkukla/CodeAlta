using Avalonia.Interactivity;

namespace CodeAlta.Desktop.Native;

internal sealed partial class WorkspacePane
{
    private void ExtensionsClick(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        var pane = _window.Active;
        pane.SavePrompt();
        var active = pane._current;
        await using var extensions = new NativeExtensions(_host, _config, _options, _epoch, active?.ScopedProject, active?.ScopedSpaceId);
        await extensions.CreateWindow().ShowDialog(_window);
        if (_lifetime.IsCancellationRequested) return;
        await ReloadAsync();
        if (pane._current is { } tab) pane.SetProvider(tab);
    });
}
