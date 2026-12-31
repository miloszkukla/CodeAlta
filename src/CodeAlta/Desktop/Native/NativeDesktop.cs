using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Hosting;
using CodeAlta.Orchestration.Hosting;

namespace CodeAlta.Desktop.Native;

/// <summary>Owns the Avalonia message loop and the host for the lifetime of its window.</summary>
internal sealed class NativeDesktop(DesktopLaunchOptions options, CodeAltaSingleInstanceGuard lease)
{
    private readonly CancellationTokenSource _stopping = new();
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task _host = Task.CompletedTask;
    private bool _closing;
    private bool _exiting;
    private int _exitCode;

    internal static int Run(DesktopLaunchOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        // Both desktops write the same sessions. Acquire the profile before even opening its log.
        var profile = CodeAltaInstanceProfile.Create(options.CatalogRoot, options.Developer);
        using var guard = CodeAltaSingleInstanceGuard.Acquire(profile.LockFilePath);
        using var telemetry = CodeAltaTelemetry.StartFromEnvironment("alta");
        var launch = options with { Network = CodeAltaNetwork.Start(options.CatalogRoot) };
        return DesktopApplication.Run(launch, current => new NativeDesktop(current, guard).RunWindow());
    }

    private int RunWindow()
    {
        DesktopThreadPool.Configure();
        using (_stopping)
        {
            // CodeAlta already parsed the arguments. A prompt must never be treated as a toolkit option.
            return AppBuilder.Configure<NativeApp>().UsePlatformDetect().WithInterFont()
                .StartWithClassicDesktopLifetime([], lifetime => lifetime.Startup += (_, _) => Open(lifetime));
        }
    }

    private void Open(IClassicDesktopStyleApplicationLifetime lifetime)
    {
        var window = new NativeWindow(options);
        var signals = DesktopExitSignals.Start(() => Dispatcher.UIThread.Post(window.Close));
        lifetime.Exit += (_, _) => signals?.Dispose();
        lifetime.MainWindow = window;
        window.Opened += (_, _) => _host = RunHostAsync(window);
        window.Closing += async (_, e) =>
        {
            if (_exiting) return;
            e.Cancel = true;
            if (_closing) return;
            _closing = true;
            // Do not re-enter Closing if there is nothing to confirm or join.
            await Task.Yield();
            try
            {
                if (!options.Automated && !await window.ConfirmCloseAsync()) return;
                var canceled = _stopping.CancelAsync();
                try { await window.OnStoppingAsync(); }
                catch (Exception failure)
                {
                    _exitCode = 1;
                    DesktopLogging.ReportFailure(failure, "Closing Avalonia workspace failed.");
                }
                _closed.TrySetResult();
                await canceled;
                await _host;
                _exiting = true;
                lifetime.Shutdown(_exitCode);
            }
            finally { _closing = false; }
        };
    }

    private async Task RunHostAsync(NativeWindow window)
    {
        var token = _stopping.Token;
        try
        {
            // Read the HWND on the UI thread. The window stays open until the host is disposed.
            var owner = OperatingSystem.IsWindows() ? window.TryGetPlatformHandle()?.Handle ?? 0 : 0;
            await Task.Run(() => NativeDesktopHost.RunAsync(options, lease, ShowAsync, token, owner));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception failure)
        {
            _exitCode = 1;
            DesktopLogging.ReportFailure(failure, "Avalonia desktop host failed.");
            if (!token.IsCancellationRequested)
                window.OnFailed(DesktopApplication.StartFailure(failure, Path.Combine(options.DataRoot, "logs")));
        }

        async Task ShowAsync(CodeAltaHost host, GlobalConfigService configuration, ProviderLoginService login, string epoch, NativeServices services)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!token.IsCancellationRequested) window.OnReady(host, configuration, login, epoch, services);
            });
            await _closed.Task.ConfigureAwait(false);
        }
    }
}
