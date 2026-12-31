using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using CodeAlta.Desktop.Native;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Hosting;
using CodeAlta.Orchestration.Hosting;

namespace CodeAlta.Desktop.Tests;

[TestClass]
[DoNotParallelize]
public sealed class NativeSearchWindowTests
{
    [TestMethod]
    public Task Overview_BrowsesOneKind_SearchesItAndShowsProfileActivity() => NativeUiTest.RunAsync(async () =>
    {
        using var timeout = new CancellationTokenSource(TestTime.Seconds(35));
        var root = Directory.CreateTempSubdirectory("alta-native-search-");
        try
        {
            string Folder(string name) => root.CreateSubdirectory(name).FullName;
            var catalog = Folder("catalog");
            var folder = Folder("project");
            var launch = new DesktopLaunchOptions(Folder("data"), catalog, new(folder, Folder("home"), root.FullName, Folder("builtin")))
            {
                UseAvalonia = true, Projects = [folder], Spaces = ["work"],
            };
            await File.WriteAllTextAsync(Path.Combine(catalog, "config.toml"), "[providers]", timeout.Token);
            var profile = CodeAltaInstanceProfile.Create(catalog, developer: false);
            using var guard = CodeAltaSingleInstanceGuard.Acquire(profile.LockFilePath);
            await NativeDesktopHost.RunAsync(launch, guard, async (host, config, login, epoch, services) =>
            {
                var workspace = await new NativeSessions(host).LoadAsync(timeout.Token);
                var search = services.Search;
                Assert.AreEqual("ok", search.RegisterCommands(new(epoch, [
                    new("palette", "Find the pelican", "Navigation", "Opens a pelican", "ocean", "Ctrl+P"),
                    new("home", "Back home", "Navigation", "Go home", "start", "Ctrl+H"),
                ])).Status);
                while (!(await search.QueryAsync(new(epoch, "pelican", ["command"], null, null, 5, false, null, null), timeout.Token))
                    .Hits.Any(hit => hit.Ref == "command:palette"))
                    await Task.Delay(20, timeout.Token);

                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    var window = new NativeSearchWindow(search, epoch, workspace, null, _ => Task.CompletedTask, null, ["palette"]);
                    window.Show();
                    try
                    {
                        var notice = window.FindControl<SelectableTextBlock>("Notice")!;
                        async Task Loaded()
                        {
                            while (notice.Text == "Loading…") await Task.Delay(20, timeout.Token);
                        }
                        await Loaded();
                        var sections = window.FindControl<TabControl>("Sections")!;
                        var kinds = window.FindControl<WrapPanel>("Kinds")!;
                        var commands = kinds.Children.OfType<Button>().SingleOrDefault(b =>
                            b.Content?.ToString()?.StartsWith("command ", StringComparison.Ordinal) == true);
                        Assert.IsNotNull(commands, notice.Text);
                        commands.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        await Loaded();
                        Assert.AreEqual(1, sections.SelectedIndex);
                        var results = window.FindControl<ListBox>("Results")!;
                        Assert.AreEqual(2, results.Items.Count, notice.Text);
                        var query = window.FindControl<TextBox>("Query")!;
                        query.Focus();
                        query.Text = "pelican";
                        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                        await Loaded();
                        Assert.AreEqual(1, results.Items.Count, notice.Text);
                        Assert.AreEqual("command:palette", (results.SelectedItem as LocalSearchHit)?.Ref);
                        Assert.AreEqual("Find the pelican", window.FindControl<TextBlock>("HitTitle")!.Text);
                        Assert.IsTrue(window.FindControl<Button>("OpenCommand")!.IsVisible);
                        sections.SelectedIndex = 2;
                        await Loaded();
                        Assert.IsFalse(string.IsNullOrEmpty(window.FindControl<TextBlock>("Totals")!.Text), notice.Text);
                        using var frame = window.CaptureRenderedFrame();
                        Assert.IsNotNull(frame);
                    }
                    finally { window.Close(); }
                });
            }, timeout.Token);
        }
        finally { root.Delete(recursive: true); }
    });
}
