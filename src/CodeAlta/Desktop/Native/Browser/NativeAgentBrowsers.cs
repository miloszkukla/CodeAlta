using System.Collections.Concurrent;
using CodeAlta.Browser.Discovery;
using CodeAlta.Browser.Drivers;
using CodeAlta.Catalog;
using CodeAlta.Orchestration.Hosting;
using CodeAlta.Plugin.Browser;

namespace CodeAlta.Desktop.Native;

/// <summary>Session grants live in memory only. They never expose the browser used for manual browsing.</summary>
internal sealed class NativeAgentBrowsers : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, Grant> _grants = new(StringComparer.Ordinal);
    private volatile bool _stopping;
    private sealed class Grant
    {
        internal readonly CancellationTokenSource Source = new();
        internal CancellationToken Token { get; }
        internal Grant() => Token = Source.Token;
    }

    internal NativeAgentBrowsers(CatalogOptions catalog, BrowserEnvironment? environment = null)
    {
        Host = new BrowserPluginHost(catalog.StateRoot)
        {
            // No embedded browser, persistent profiles, sign-ins, custom executables or user browser access.
            HasUser = false,
            SecretRoots = [catalog.GlobalRoot, catalog.StateRoot],
            ChromeForTestingRoot = catalog.ChromeForTestingRoot,
            Environment = environment ?? BrowserEnvironment.Current(),
            SessionAccess = Access,
        };
    }

    internal BrowserPluginHost Host { get; }
    private CancellationToken Access(string sessionId) =>
        !_stopping && _grants.TryGetValue(sessionId, out var grant) ? grant.Token : new CancellationToken(canceled: true);
    internal bool Allowed(string? sessionId) => Host.Permitted(sessionId);
    internal bool Available => Host.Current is not null;

    internal void Attach(CodeAltaHost host)
    {
        Host.WorkFolder = (id, token) => DesktopApplication.SessionFolderAsync(host, id, token);
        Host.Sandbox = async (id, token) =>
            DesktopBrowser.Sandbox(await host.RuntimeService.GetSandboxReachAsync(id, token).ConfigureAwait(false));
        Host.RequestPermission = async (id, request, token) =>
            await host.RuntimeService.Permissions.RequestForSessionAsync(id, request, token).ConfigureAwait(false);
        host.RuntimeService.SessionDeleted += Release;
    }

    internal async Task AllowAsync(NativeSession session, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_stopping, this);
        var plugin = Host.Current ?? throw new InvalidOperationException("The Browser plugin is disabled in this workspace.");
        var grant = new Grant();
        if (!_grants.TryAdd(session.Id, grant))
        {
            grant.Source.Dispose();
            return;
        }
        try
        {
            var problem = await Task.Run(() => plugin.PrepareIsolatedAsync(session.Id, session.WorkingDirectory, token), token)
                .ConfigureAwait(false);
            if (problem is not null) throw new InvalidOperationException(problem);
            token.ThrowIfCancellationRequested();
            grant.Token.ThrowIfCancellationRequested();
        }
        catch
        {
            if (_grants.TryRemove(new KeyValuePair<string, Grant>(session.Id, grant)))
                await CloseAsync(session.Id, grant).ConfigureAwait(false);
            throw;
        }
    }

    internal void Release(string sessionId) => _ = RevokeAsync(sessionId);

    internal Task RevokeAsync(string sessionId) => _grants.TryRemove(sessionId, out var grant)
        ? CloseAsync(sessionId, grant) : Task.CompletedTask;

    private async Task CloseAsync(string sessionId, Grant grant)
    {
        try
        {
            var canceled = grant.Source.CancelAsync();
            if (Host.Current is { } plugin) await plugin.DeactivateAsync(sessionId).ConfigureAwait(false);
            await canceled.ConfigureAwait(false);
        }
        catch (Exception ex) { DesktopLogging.ReportFailure(ex, "Closing the agent browser failed."); }
        finally { grant.Source.Dispose(); }
    }

    internal BrowserAgentSession? Current(string? sessionId) =>
        Allowed(sessionId) ? Host.Current?.SessionOf(sessionId) : null;

    internal async Task<byte[]> CaptureAsync(string sessionId, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, Access(sessionId));
        lifetime.CancelAfter(TimeSpan.FromSeconds(10));
        if (Current(sessionId) is not { IsOpen: true, PageCount: > 0 } browser ||
            await browser.SelectedPageAsync(lifetime.Token).ConfigureAwait(false) is not { IsClosed: false, Dialog: null } page)
            throw new InvalidOperationException("There is no active page available for preview.");
        var image = await page.ScreenshotAsync(new ScreenshotRequest { Format = "jpeg", Quality = 80 }, lifetime.Token)
            .ConfigureAwait(false);
        lifetime.Token.ThrowIfCancellationRequested();
        return image;
    }

    public async ValueTask DisposeAsync()
    {
        _stopping = true;
        foreach (var id in _grants.Keys) await RevokeAsync(id).ConfigureAwait(false);
    }
}
