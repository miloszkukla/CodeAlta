using System.Collections.Concurrent;
using CodeAlta.Browser.Drivers;
using CodeAlta.Browser.Drivers.Cdp;
using CodeAlta.Browser.Launch;
using CodeAlta.Browser.Tools;
using CodeAlta.Desktop.Browser;

namespace CodeAlta.Desktop.Native;

/// <summary>A user-operated browser. Each window gets a fresh profile and no connection to a session's tools.</summary>
internal sealed class NativeBrowser(Func<IReadOnlyList<int>> reserved)
{
    private readonly ConcurrentDictionary<int, Task> _debugging = new();

    internal IReadOnlyList<int> ReservedPorts() => [.. reserved(), .. _debugging.Keys];

    internal Uri Address(string? text)
    {
        if (BrowserAddress.Parse(text) is not { } address || Refusal(address, BrowserRequestKind.Page) is not null)
            throw new InvalidOperationException("Enter a web address outside CodeAlta’s control ports.");
        return address;
    }

    internal string? Refusal(Uri url, BrowserRequestKind kind)
    {
        if (BrowserAddress.IsReserved(url, ReservedPorts())) return "CodeAlta control ports are private.";
        if (kind == BrowserRequestKind.Resource) return null;
        var allowed = kind == BrowserRequestKind.Frame ? BrowserAddress.IsAllowedFrame(url) : BrowserAddress.IsAllowed(url);
        return allowed && url.UserInfo.Length == 0 ? null : "This address cannot be opened here.";
    }

    private void Reserve(int port, Task exited)
    {
        _debugging[port] = exited;
        _ = exited.ContinueWith(_ => _debugging.TryRemove(new KeyValuePair<int, Task>(port, exited)), TaskScheduler.Default);
    }

    internal async Task RunAsync(Func<IBrowserContext, Task> use, CancellationToken token, NativeCanvasScript? canvas = null)
    {
        var browser = PagePrinter.FindBrowser() ?? throw new InvalidOperationException(
            "Install Chromium, Chrome or Edge to open web pages in CodeAlta.");
        var folder = Directory.CreateTempSubdirectory("alta-browser-");
        try
        {
            var launch = await ChromiumLauncher.LaunchAsync(new BrowserLaunchOptions
            {
                Executable = browser.ExecutablePath, ProfileDirectory = folder.FullName,
                Headless = true, Temporary = true, ReservePort = Reserve,
            }, token).ConfigureAwait(false);
            CdpBrowserConnection connected;
            try { connected = await CdpBrowserConnection.ConnectAsync(browser, launch.Endpoint, launch.Process, token).ConfigureAwait(false); }
            catch
            {
                await launch.Process.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            await using var connection = connected;
            await using var context = await connection.CreateContextAsync(new BrowserContextOptions
            {
                Isolated = true, GateDocuments = true, GatesLoopback = canvas is null,
                BlockedPorts = canvas is null ? ReservedPorts() : [],
                Gate = (url, kind, _) => new(Refusal(url, kind)),
                Sandboxed = canvas is not null,
                OfflineResources = canvas is null ? null : canvas.ResourceAsync,
            }, token).ConfigureAwait(false);
            await use(context).ConfigureAwait(false);
        }
        finally
        {
            try { folder.Delete(recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* A browser may still be closing. */ }
        }
    }
}
