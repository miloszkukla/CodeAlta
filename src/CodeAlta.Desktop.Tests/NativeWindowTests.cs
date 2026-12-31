using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using CodeAlta.Desktop.Native;
using CodeAlta.Orchestration.Hosting;

namespace CodeAlta.Desktop.Tests;

[TestClass]
[DoNotParallelize]
public sealed class NativeWindowTests
{
    [TestMethod]
    public void Filter_KeepsTheParentOfAMatchingSessionAndShowsGlobalChats()
    {
        var now = DateTimeOffset.UtcNow;
        NativeWorkspace data = new([new("p", "Library", "/library"), new("q", "App", "/app")],
            [new("a", "Release", null, "local", null, now), new("b", "Fix parser", "p", "local", null, now.AddMinutes(-4))], [], null);
        var filtered = WorkspaceRow.Filter(data, "PARSER", now).ToArray();
        CollectionAssert.AreEqual(new[] { "Library", "Fix parser" }, filtered.Select(r => r.Title).ToArray());
        Assert.AreEqual("4m", filtered[1].Detail);
        Assert.AreEqual("Release", WorkspaceRow.Filter(data, null, now).First().Title);
        Assert.AreEqual(2, WorkspaceRow.Filter(data, "library", now).Count());
    }

    [TestMethod]
    public Task Desktop_RendersAProjectAndSendsOnlyOnUserInput() => NativeUiTest.RunAsync(async () =>
    {
        var root = Directory.CreateTempSubdirectory("alta-window-");
        try
        {
            using var timeout = new CancellationTokenSource(TestTime.Seconds(40));
            var token = timeout.Token;
            var project = root.CreateSubdirectory("Library").FullName;
            var catalog = root.CreateSubdirectory("catalog").FullName;
            var provider = new AltaSessionSelectionTests.GatedProvider();
            await using var host = await CodeAltaHost.CreateAsync(new CodeAltaHostOptions
            {
                GlobalRoot = catalog, CurrentProjectPath = project, HasInteractiveUi = true, ReadsUserHome = false, StartPlugins = false,
                ReviewOwnedCommandPermissions = true, EnableOwnedAsks = true, EnableOwnedUserInput = true,
                ConfigureModelProviders = registry => registry.RegisterOrReplace(provider.Descriptor, () => provider),
            }, token);
            var options = new DesktopLaunchOptions(root.FullName, catalog, new(project, root.FullName, null, null))
            {
                UseAvalonia = true, Projects = [project], Prompt = "Summarize the changes in this project",
            };
            var window = new NativeWindow(options) { Width = 1080, Height = 700 };
            window.Show();
            try
            {
                window.OnReady(host, new(), new(), "offline");
                var prompt = window.MainPane.FindControl<TextBox>("Prompt")!;
                var send = window.MainPane.FindControl<Button>("Send")!;
                var history = window.MainPane.FindControl<StackPanel>("Messages")!;
                var error = window.MainPane.FindControl<SelectableTextBlock>("Problem")!;
                var startup = window.MainPane.FindControl<SelectableTextBlock>("Startup")!;
                async Task WaitAsync(Func<bool> done)
                {
                    while (!done())
                    {
                        if (error.IsEffectivelyVisible) Assert.Fail(error.Text!);
                        if (startup.IsEffectivelyVisible && startup.Text != "Opening workspace…") Assert.Fail(startup.Text!);
                        await Task.Delay(20, token);
                    }
                }
                await WaitAsync(() => prompt.IsEffectivelyVisible && send.IsEnabled);
                Assert.AreEqual(options.Prompt, prompt.Text);
                Assert.AreEqual(0, provider.Turns.Count);
                Assert.IsTrue(window.MainPane.FindControl<StackPanel>("ProjectActions")!.IsEffectivelyVisible);
                using var start = window.CaptureRenderedFrame();
                Assert.IsNotNull(start);
                window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                await WaitAsync(() => history.GetVisualDescendants().OfType<SelectableTextBlock>().Any(t =>
                    t.Inlines?.OfType<Avalonia.Controls.Documents.Run>().Any(r => r.Text == "done") == true));
                Assert.AreEqual(1, provider.Turns.Count);
                Assert.IsTrue(string.IsNullOrEmpty(prompt.Text));
                using var result = window.CaptureRenderedFrame();
                Assert.IsNotNull(result);
                window.KeyPressQwerty(PhysicalKey.F, OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control);
                var find = window.MainPane.FindControl<TextBox>("FindText")!;
                Assert.IsTrue(find.IsEffectivelyVisible);
                find.Text = "DONE";
                await WaitAsync(() => history.Children.Any(card => card.Classes.Contains("match")));
                Assert.AreEqual("1 of 1", window.MainPane.FindControl<TextBlock>("Matches")!.Text);
                window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
                Assert.IsFalse(find.IsEffectivelyVisible);
                var chats = window.MainPane.FindControl<Button>("ChatsButton")!;
                var ui = new NativeUiTools();
                ui.Attach(window);
                var snapshot = ui.Tools.Single(t => t.Name == "take_snapshot");
                var fill = ui.Tools.Single(t => t.Name == "fill");
                var tree = await snapshot.CallAsync(default, token);
                Assert.IsFalse(tree.IsError, tree.Text);
                var uid = tree.Text.Split('\n').Single(line => line.EndsWith(" TextBox Prompt", StringComparison.Ordinal)).Split(' ')[0][4..];
                var arguments = JsonSerializer.SerializeToElement(new { uid, value = "Keep this draft" });
                var modal = new Window();
                var closed = modal.ShowDialog(window);
                try
                {
                    Assert.IsTrue((await fill.CallAsync(arguments, token)).IsError);
                    Assert.IsTrue(string.IsNullOrEmpty(prompt.Text));
                }
                finally
                {
                    modal.Close();
                    await closed;
                }
                var change = await fill.CallAsync(arguments, token);
                Assert.IsFalse(change.IsError, change.Text);
                Assert.AreEqual("Keep this draft", prompt.Text);
                await snapshot.CallAsync(default, token);
                Assert.IsTrue((await fill.CallAsync(arguments, token)).IsError);
                chats.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.IsTrue(string.IsNullOrEmpty(prompt.Text));
                Assert.IsFalse(window.MainPane.FindControl<StackPanel>("ProjectActions")!.IsVisible);
                var explorer = window.MainPane.FindControl<ListBox>("Explorer")!;
                await WaitAsync(() => explorer.Items.OfType<WorkspaceRow>().Any(row => row.Session is not null));
                explorer.SelectedItem = explorer.Items.OfType<WorkspaceRow>().First(row => row.Session is not null);
                Assert.AreEqual("Keep this draft", prompt.Text);

                await WaitAsync(() => window.MainPane.CanMoveCurrentTab);
                window.MainPane.Split(true);
                Assert.IsNotNull(window.Secondary);
                Assert.AreEqual("Keep this draft", window.Secondary.FindControl<TextBox>("Prompt")!.Text);
                Assert.AreEqual(1, window.AllPanes.SelectMany(p => p.SessionIds).Count());
                await window.MergeAsync();
                Assert.IsNull(window.Secondary);
                Assert.AreEqual("Keep this draft", prompt.Text);
                var child = window.NewWorkspace();
                Assert.AreEqual(2, window.AllPanes.Count());
                Assert.IsTrue(child.Ready);
                Assert.AreEqual(1, provider.Turns.Count);
            }
            finally
            {
                await window.OnStoppingAsync();
                window.Close();
            }
        }
        finally { root.Delete(recursive: true); }
    });
}
