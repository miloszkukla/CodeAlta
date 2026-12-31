using Avalonia;
using Avalonia.Headless;
using CodeAlta.Desktop.Native;

namespace CodeAlta.Desktop.Tests;

/// <summary>Use the actual styles, layout, font rendering and Skia binaries of the desktop, without a display server.</summary>
internal static class NativeUiTest
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<NativeApp>()
        .UseSkia().UseHarfBuzz().WithInterFont()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });

    internal static async Task RunAsync(Func<Task> test)
    {
        using var timeout = new CancellationTokenSource(TestTime.Seconds(60));
        var session = HeadlessUnitTestSession.StartNew(typeof(NativeUiTest), AvaloniaTestIsolationLevel.PerTest);
        try
        {
            await session.Dispatch(async () =>
            {
                await test();
                return true;
            }, timeout.Token);
        }
        finally
        {
            // Dispatch can resume its caller inline on the UI thread. Dispose joins that thread.
            await Task.Run(session.Dispose);
        }
    }
}
