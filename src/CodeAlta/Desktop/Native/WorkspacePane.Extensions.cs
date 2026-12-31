using Avalonia.Interactivity;

namespace CodeAlta.Desktop.Native;

internal sealed partial class WorkspacePane
{
    private void ExtensionsClick(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        await using var extensions = new NativeExtensions(_host, _config, _options, _epoch, _current?.Project);
        await extensions.CreateWindow().ShowDialog(_window);
        if (_lifetime.IsCancellationRequested) return;
        await ReloadAsync();
        if (_current is { } tab) SetProvider(tab);
    });
}
