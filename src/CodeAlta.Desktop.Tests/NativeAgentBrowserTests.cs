using System.Net;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using CodeAlta.Agent;
using CodeAlta.Browser.Discovery;
using CodeAlta.Browser.Drivers;
using CodeAlta.Browser.Tools;
using CodeAlta.Catalog;
using CodeAlta.Desktop.Native;
using CodeAlta.LiveTool;
using CodeAlta.Plugin.Browser;
using CodeAlta.Plugins;
using CodeAlta.Plugins.Abstractions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace CodeAlta.Desktop.Tests;

[TestClass]
[DoNotParallelize]
public sealed class NativeAgentBrowserTests
{
    private static readonly NativeSession Session = new("session-A", "Inspect checkout", "project", "test", null, DateTimeOffset.UtcNow);

    [TestMethod]
    public async Task IsolatedAgent_CanInspectALoopbackPageAndPreviewIt_WhileItsDebugPortStaysPrivate()
    {
        var executable = PagePrinter.FindBrowser()?.ExecutablePath;
        if (executable is null) Assert.Inconclusive("An installed Chromium browser is required.");
        using var timeout = new CancellationTokenSource(TestTime.Seconds(60));
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        await using var site = builder.Build();
        site.MapGet("/", () => Results.Content("<!doctype html><title>Local fixture</title><h1>Agent workspace</h1>", "text/html"));
        await site.StartAsync(timeout.Token);
        await using var fixture = new Fixture(executable);
        await fixture.StartAsync();
        var agents = fixture.Agents;
        var personal = new NativeBrowser(() => agents.Host.DebuggingPorts);
        agents.Host.ReservedPorts = personal.ReservedPorts;
        await agents.AllowAsync(Session, timeout.Token);
        var tools = (await fixture.BeforeRunAsync(Session.Id))!.AdditionalTools;
        var go = tools.Single(tool => tool.Spec.Name == "navigate_page");
        var result = await CallAsync(go, Session.Id, JsonSerializer.Serialize(new { type = "url", url = site.Urls.Single() }));
        Assert.IsTrue(result.Success, result.Error);
        var snapshot = await CallAsync(tools.Single(tool => tool.Spec.Name == "take_snapshot"), Session.Id, "{}");
        Assert.IsTrue(snapshot.Success, snapshot.Error);
        Assert.IsTrue(snapshot.Items.OfType<AgentToolResultItem.Text>().Any(item => item.Value.Contains("Agent workspace", StringComparison.Ordinal)));
        var preview = await agents.CaptureAsync(Session.Id, timeout.Token);
        Assert.IsTrue(preview.Length > 512 && preview[0] == 0xff && preview[1] == 0xd8);
        var port = agents.Host.DebuggingPorts.Single();
        Assert.ThrowsExactly<InvalidOperationException>(() => personal.Address($"127.0.0.1:{port}"));
        await agents.RevokeAsync(Session.Id);
        Assert.IsFalse((await CallAsync(go, Session.Id, "{}")).Success);
        await site.StopAsync(timeout.Token);
    }

    [TestMethod]
    public async Task BrowserTools_AreOffUntilGrantedToOneSession_AndCachedHandlersRespectRevocation()
    {
        await using var fixture = new Fixture();
        await fixture.StartAsync();
        var agents = fixture.Agents;
        var plugin = agents.Host.Current!;
        Assert.IsNull(await fixture.BeforeRunAsync(Session.Id));
        Assert.IsNotNull(await plugin.PrepareIsolatedAsync(Session.Id, null, default));
        Assert.IsFalse(agents.Allowed(Session.Id));

        await agents.AllowAsync(Session, default);
        var browser = agents.Current(Session.Id);
        Assert.IsNotNull(browser);
        Assert.IsTrue(browser.Target.Headless);
        Assert.IsFalse(browser.IsOpen, "Opt-in does not start a browser process.");
        Assert.AreEqual(BrowserProfileKind.Isolated, browser.Target.Profile.Kind);
        Assert.IsNull(agents.Host.Embedded);
        Assert.IsNull(agents.Host.SignIn);
        Assert.IsFalse(agents.Host.HasUser);
        Assert.IsNull(await fixture.BeforeRunAsync("session-B"));
        var result = await fixture.BeforeRunAsync(Session.Id);
        Assert.IsTrue(result!.AdditionalToolsFollowSandbox);
        var snapshot = result.AdditionalTools.Single(tool => tool.Spec.Name == "take_snapshot");
        Assert.IsFalse((await CallAsync(snapshot, "session-B", "{}")).Success);

        var ports = new List<int> { 47123 };
        agents.Host.ReservedPorts = () => ports;
        Assert.IsNotNull(await browser.CheckAsync(new("http://127.0.0.1:47123/"), BrowserRequestKind.Page, true, default));
        ports.Add(47124);
        Assert.IsNotNull(await browser.CheckAsync(new("http://localhost:47124/"), BrowserRequestKind.Resource, false, default));
        Assert.IsNotNull(await browser.CheckAsync(new("http://app.localhost:47124/"), BrowserRequestKind.Frame, false, default));

        var consent = agents.Host.SessionAccess!(Session.Id);
        await agents.RevokeAsync(Session.Id);
        Assert.IsTrue(consent.IsCancellationRequested);
        Assert.IsNull(agents.Current(Session.Id));
        Assert.IsFalse(plugin.IsActive(Session.Id));
        Assert.IsNull(await fixture.BeforeRunAsync(Session.Id));
        Assert.IsFalse((await CallAsync(snapshot, Session.Id, "{}")).Success);
    }

    [TestMethod]
    public async Task AgentBrowser_HonorsSandboxAndRequiresExplicitApprovalForFileOperations()
    {
        await using var fixture = new Fixture();
        await fixture.StartAsync();
        var agents = fixture.Agents;
        agents.Host.Sandbox = (_, _) => ValueTask.FromResult<BrowserSandbox?>(new("blocked", [], [], null) { Mode = "off" });
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => agents.AllowAsync(Session, default));
        Assert.IsFalse(agents.Allowed(Session.Id));
        agents.Host.Sandbox = (_, _) => ValueTask.FromResult<BrowserSandbox?>(null);
        await agents.AllowAsync(Session, default);
        List<AgentPermissionRequest> requests = [];
        agents.Host.RequestPermission = (id, request, _) =>
        {
            Assert.AreEqual(Session.Id, id);
            requests.Add(request);
            return ValueTask.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.Deny));
        };
        var tools = (await fixture.BeforeRunAsync(Session.Id))!.AdditionalTools;
        var upload = tools.Single(tool => tool.Spec.Name == "upload_file");
        var snapshot = tools.Single(tool => tool.Spec.Name == "take_snapshot");
        Assert.IsFalse((await CallAsync(upload, Session.Id, """{"uid":"1","filePaths":["report.pdf"]}""")).Success);
        Assert.IsFalse((await CallAsync(snapshot, Session.Id, """{"filePath":"snapshot.txt"}""")).Success);
        Assert.AreEqual(2, requests.Count);
        Assert.IsTrue(requests.All(request => request is AgentGenericPermissionRequest
            { RequiresUserDecision: true, Kind: "providerAction", ReviewDescription.Length: > 0 }));
        Assert.IsFalse(agents.Current(Session.Id)!.IsOpen);
        agents.Host.Sandbox = (_, _) => ValueTask.FromResult<BrowserSandbox?>(new("blocked", [], [], null) { Mode = "off" });
        Assert.IsNull(await fixture.BeforeRunAsync(Session.Id));
        Assert.IsFalse(agents.Host.Current!.IsActive(Session.Id));
    }

    [TestMethod]
    public async Task Revoke_DuringPermissionReview_CancelsTheCallAndIgnoresALateApproval()
    {
        using var timeout = new CancellationTokenSource(TestTime.Seconds(15));
        await using var fixture = new Fixture();
        await fixture.StartAsync();
        var agents = fixture.Agents;
        await agents.AllowAsync(Session, timeout.Token);
        var tools = (await fixture.BeforeRunAsync(Session.Id))!.AdditionalTools;
        var asked = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<AgentPermissionDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        agents.Host.RequestPermission = (_, _, token) =>
        {
            asked.TrySetResult(token);
            return new ValueTask<AgentPermissionDecision>(answer.Task);
        };
        var operation = CallAsync(tools.Single(tool => tool.Spec.Name == "take_snapshot"), Session.Id, """{"filePath":"report.txt"}""");
        var requestToken = await asked.Task.WaitAsync(timeout.Token);
        await agents.RevokeAsync(Session.Id);
        Assert.IsTrue(requestToken.IsCancellationRequested);
        await agents.AllowAsync(Session, timeout.Token);
        answer.SetResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce));
        Assert.IsFalse((await operation.WaitAsync(timeout.Token)).Success);
        Assert.IsFalse(agents.Current(Session.Id)!.IsOpen);
    }

    [TestMethod]
    public Task AgentBrowserWindow_RequiresTheButtonToCreateADraft_AndCanRevoke() => NativeUiTest.RunAsync(async () =>
    {
        using var timeout = new CancellationTokenSource(TestTime.Seconds(15));
        await using var fixture = new Fixture();
        await fixture.StartAsync();
        var created = 0;
        var dialog = new NativeAgentBrowserWindow(fixture.Agents, null, "Project", "test", _ =>
        {
            created++;
            return Task.FromResult(Session);
        });
        dialog.Show();
        try
        {
            var change = dialog.FindControl<Button>("ChangeAccess")!;
            Assert.AreEqual(0, created);
            Assert.IsFalse(fixture.Agents.Allowed(Session.Id));
            change.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            while (!change.IsEnabled) await Task.Delay(20, timeout.Token);
            Assert.AreEqual(1, created);
            Assert.IsTrue(fixture.Agents.Allowed(Session.Id), dialog.FindControl<TextBlock>("Notice")!.Text);
            Assert.IsTrue(dialog.FindControl<TextBlock>("Status")!.Text!.Contains("Isolated", StringComparison.Ordinal));
            change.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            while (!change.IsEnabled) await Task.Delay(20, timeout.Token);
            Assert.IsFalse(fixture.Agents.Allowed(Session.Id));
        }
        finally { dialog.Close(); }
    });

    private static async Task<AgentToolResult> CallAsync(AgentToolDefinition tool, string id, string arguments)
    {
        using var document = JsonDocument.Parse(arguments);
        using var timeout = new CancellationTokenSource(TestTime.Seconds(45));
        return await tool.Handler(new AgentToolInvocation(new ModelProviderId("test"), id, "call", tool.Spec.Name,
            document.RootElement.Clone()), timeout.Token);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("alta-native-agent-browser-");
        private readonly DesktopPluginUi _ui = new();
        private readonly DesktopCanvases _canvases;
        private readonly PluginRuntimeManager _runtime = new();
        private readonly DesktopPluginServices _services;
        internal NativeAgentBrowsers Agents { get; }

        internal Fixture(string? executable = null)
        {
            _canvases = new DesktopCanvases(_ui);
            _services = new DesktopPluginServices(new PluginAltaServiceBridge(), _ui, _canvases);
            var program = executable ?? Path.Combine(_root.FullName, "chrome.exe");
            if (executable is null) File.WriteAllText(program, "");
            Agents = new NativeAgentBrowsers(new CatalogOptions { GlobalRoot = _root.FullName }, new BrowserEnvironment
            {
                Platform = BrowserPlatform.Windows, Home = _root.FullName, Variable = _ => null,
                AppPath = name => name == "chrome.exe" ? program : null,
            });
        }

        internal async Task StartAsync()
        {
            await _runtime.StartAsync(new PluginRuntimeManagerOptions
            {
                GlobalRoot = _root.FullName, Frontend = PluginFrontends.Desktop, Services = _services,
                BuiltIns = [DesktopPlugins.BrowserDefinition(Agents.Host, PluginFrontends.Desktop)],
            });
            Assert.IsTrue(Agents.Available);
        }

        internal ValueTask<PluginBeforeAgentRunResult?> BeforeRunAsync(string sessionId) =>
            Agents.Host.Current!.OnBeforeAgentRunAsync(new PluginBeforeAgentRunContext
            {
                Plugin = PluginDescriptorFactory.FromType(typeof(BrowserPlugin)), Services = _services, SessionId = sessionId,
            });

        public async ValueTask DisposeAsync()
        {
            await Agents.DisposeAsync();
            await _runtime.DisposeAsync();
            _canvases.Dispose();
            _ui.Dispose();
            _root.Delete(recursive: true);
        }
    }
}
