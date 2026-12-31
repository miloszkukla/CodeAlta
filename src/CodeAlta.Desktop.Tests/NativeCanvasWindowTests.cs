using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using CodeAlta.Desktop.Native;
using CodeAlta.LiveTool;
using CodeAlta.Plugins;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Desktop.Tests;

[TestClass]
[DoNotParallelize]
public sealed class NativeCanvasWindowTests
{
    [TestMethod]
    public Task Canvas_ReceivesPluginPushAndSendsEditedFieldsToTheSameInstance() => NativeUiTest.RunAsync(async () =>
    {
        using var timeout = new CancellationTokenSource(TestTime.Seconds(35));
        var root = Directory.CreateTempSubdirectory("alta-native-canvas-");
        try
        {
            using var ui = new DesktopPluginUi();
            using var broker = new DesktopCanvases(ui);
            var plugin = new CanvasesRpcTests.CanvasFixturePlugin();
            await using var runtime = new PluginRuntimeManager();
            await runtime.StartAsync(new PluginRuntimeManagerOptions
            {
                GlobalRoot = root.FullName, Frontend = PluginFrontends.Desktop,
                Services = new DesktopPluginServices(new PluginAltaServiceBridge(), ui, broker),
                BuiltIns = [new BuiltInPluginDefinition
                {
                    Id = "canvas-fixture", DisplayName = "Canvas fixture", PluginType = plugin.GetType(), Factory = () => plugin,
                }],
            });
            var canvases = new NativeCanvases(broker, "offline");
            broker.Attach(runtime, () => canvases.Space);
            canvases.Attach(null);
            var owner = new Window();
            owner.Show();
            try
            {
                var showing = canvases.ShowAsync(owner, null, null, null);
                var dialog = owner.OwnedWindows.OfType<CanvasWindow>().Single();
                var catalog = dialog.FindControl<ListBox>("Catalog")!;
                catalog.SelectedItem = catalog.Items.Cast<object>().Single(row => row.ToString()!.StartsWith("Board ·", StringComparison.Ordinal));
                var body = dialog.FindControl<ContentControl>("Body")!;
                async Task WaitAsync(Func<bool> done)
                {
                    while (!done()) await Task.Delay(20, timeout.Token);
                }
                await WaitAsync(() => body.Content is not null && body.IsEnabled);
                var instance = plugin.Contexts.Single();
                Assert.IsTrue(instance.Value.IsVisible);
                await instance.Value.UpdateAsync("""<input name="note"><button data-alta-action="tick" data-alta-value="one">Save</button>""");
                await WaitAsync(() => body.GetVisualDescendants().OfType<TextBox>().Any());
                body.GetVisualDescendants().OfType<TextBox>().Single().Text = "native";
                body.GetVisualDescendants().OfType<Button>().Single().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitAsync(() => body.GetVisualDescendants().OfType<TextBlock>().Any(label => label.Text == "ticked one native"));
                Assert.AreEqual(instance.Key, plugin.Actions.Single().Instance);
                canvases.Focus("other");
                dialog.Close();
                await showing.WaitAsync(timeout.Token);
                Assert.AreEqual(instance.Key, plugin.Closed.Single());
                Assert.AreEqual("other", broker.ShownSpaceId);
            }
            finally
            {
                await canvases.StopAsync();
                owner.Close();
            }
        }
        finally { root.Delete(recursive: true); }
    });
}
