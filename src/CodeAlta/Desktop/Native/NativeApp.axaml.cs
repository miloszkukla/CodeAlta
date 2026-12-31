using Avalonia;
using Avalonia.Markup.Xaml;

namespace CodeAlta.Desktop.Native;

internal sealed partial class NativeApp : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);
}
