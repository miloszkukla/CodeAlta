using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using CodeAlta.Browser.Tools;
using CodeAlta.Desktop.Native;
using CodeAlta.Desktop.Rpc;
using CodeAlta.LiveTool;
using CodeAlta.Plugins;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Desktop.Tests;

[TestClass]
[DoNotParallelize]
public sealed class NativeCanvasScriptTests
{
    private sealed class Board : PluginBase
    {
        internal PluginCanvasContext? CanvasContext { get; private set; }

        public override IEnumerable<PluginCanvasContribution> GetCanvases()
        {
            yield return new PluginCanvasContribution
            {
                Id = "board", Title = "Board", Open = (canvas, _) =>
                {
                    CanvasContext = canvas;
                    canvas.Rpc.Handle<JsonElement, JsonElement>("echo", (data, _) => ValueTask.FromResult(data));
                    return ValueTask.FromResult(PluginCanvasView.Html("") with
                    {
                        Script = PluginScript.Inline("""
                            import {createElement, useEffect, useState} from 'react';
                            import {useAlta} from 'codealta';
                            import {label} from './label.js';
                            export default function Board() {
                              const alta = useAlta();
                              const [text, setText] = useState('Loading');
                              useEffect(() => {
                                alta.rpc.invoke('echo', {title: label}).then(result => {
                                  setText(result.title);
                                  const {projectId, sessionId, spaceId, key} = alta.context;
                                  const scoped = projectId === null && sessionId === null && spaceId === 'work' && key === 'today';
                                  alta.host.setTitle(scoped ? result.title : 'Wrong scope');
                                });
                              }, []);
                              return createElement('button', {
                                style: {position:'fixed', left:0, top:0, width:200, height:90},
                                onClick: () => alta.host.setStatus('Canvas clicked')
                              }, text);
                            }
                            """).WithModule("label.js", "export const label = 'Canvas connected';"),
                    });
                },
            };
        }
    }

    [TestMethod]
    public Task Script_UsesPackagedReactRelativeImportsAndTheInstancesRpc_ThenReceivesNativeInput() => NativeUiTest.RunAsync(async () =>
    {
        if (!PagePrinter.IsAvailable) Assert.Inconclusive("An installed Chromium browser is required.");
        var configuration = Path.GetFileName(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory))!);
        var assets = Path.Combine(DesktopArchitectureTests.SourceRoot, "CodeAlta", "bin", configuration, "net11.0", "assets");
        if (!File.Exists(Path.Combine(assets, "neoastra-assets.json"))) Assert.Inconclusive("This build skipped frontend assets.");

        using var timeout = new CancellationTokenSource(TestTime.Seconds(40));
        var token = timeout.Token;
        var root = Directory.CreateTempSubdirectory("alta-native-script-");
        try
        {
            using var ui = new DesktopPluginUi();
            using var broker = new DesktopCanvases(ui);
            var board = new Board();
            var browser = new NativeBrowser(static () => []);
            await using var runtime = new PluginRuntimeManager();
            await runtime.StartAsync(new PluginRuntimeManagerOptions
            {
                GlobalRoot = root.FullName, Frontend = PluginFrontends.Desktop,
                Services = new DesktopPluginServices(new PluginAltaServiceBridge(), ui, broker),
                BuiltIns = [new BuiltInPluginDefinition
                {
                    Id = "board-fixture", DisplayName = "Board fixture", PluginType = typeof(Board), Factory = () => board,
                }],
            });
            var canvases = new NativeCanvases(broker, "offline", browser);
            broker.Attach(runtime, () => null);
            var request = new CanvasOpenRequest("offline", "builtin:board-fixture", "board", "work", "p1", "s1", "today", true);
            var opened = await canvases.Service.OpenAsync(request, token);
            Assert.AreEqual("ok", opened.Status);
            using var script = new NativeCanvasScript(canvases, opened, NativeCanvasScript.LoadAssets(assets), _ => Assert.Fail());
            foreach (var target in new[] { "https://example.org/", "http://localhost:8765/", "file:///test", "https://canvas.invalid/index.html",
                "https://canvas.invalid/plugin/other/version/entry.js", "https://canvas.invalid/lib/app/search.js" })
            {
                Assert.IsNull(await script.ResourceAsync(new(target), false), target);
                Assert.IsNull(await script.ResourceAsync(new(target), true), target);
            }
            Assert.IsNotNull(await script.ResourceAsync(new(new Uri(NativeCanvasScript.Document), opened.Script), false));

            async Task Watch()
            {
                try
                {
                    await foreach (var change in canvases.Service.WatchAsync(new("offline"), token)) script.Receive(change);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            }

            var watch = Watch();
            var view = new NativeBrowserWindow(browser, null, script);
            view.Show();
            try
            {
                var image = view.FindControl<Image>("Viewport")!;
                async Task WaitAsync(Func<bool> done)
                {
                    while (!done())
                    {
                        if (!view.IsVisible || view.FindControl<TextBlock>("Empty")!.Text == "The browser is unavailable")
                            Assert.Fail(view.FindControl<SelectableTextBlock>("Status")!.Text ?? "Canvas closed.");
                        await Task.Delay(20, token);
                    }
                }
                await WaitAsync(() => image.Source is not null && script.Title.Contains(" · ", StringComparison.Ordinal));
                StringAssert.Contains(script.Title, "Canvas connected");
                await board.CanvasContext!.SetTitleAsync("Weekly board", token);
                await WaitAsync(() => view.Title?.Contains("Weekly board", StringComparison.Ordinal) == true);
                StringAssert.Contains(view.FindControl<TextBlock>("CanvasTitle")!.Text!, "Weekly board");
                Assert.IsFalse(view.FindControl<Grid>("Navigation")!.IsVisible);
                var button = image.TranslatePoint(new Point(42, 24), view)!.Value;
                view.MouseMove(button, RawInputModifiers.None);
                view.MouseDown(button, MouseButton.Left, RawInputModifiers.None);
                view.MouseUp(button, MouseButton.Left, RawInputModifiers.None);
                await WaitAsync(() => script.Status == "Canvas clicked");
            }
            finally
            {
                await view.ShutDownAsync();
                timeout.Cancel();
                await watch;
                await canvases.Service.CloseAsync(new("offline", opened.InstanceId), CancellationToken.None);
            }
        }
        finally { root.Delete(recursive: true); }
    });
}
