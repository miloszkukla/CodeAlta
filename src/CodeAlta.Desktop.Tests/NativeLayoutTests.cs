using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using CodeAlta.Desktop.Native;
using CodeAlta.Hosting;
using CodeAlta.Orchestration.Hosting;

namespace CodeAlta.Desktop.Tests;

[TestClass]
[DoNotParallelize]
public sealed class NativeLayoutTests
{
    [TestMethod]
    public Task Restart_RestoresDetachedWindowSplitAndActiveTab_WithoutDrafts() => NativeUiTest.RunAsync(async () =>
    {
        using var timeout = new CancellationTokenSource(TestTime.Seconds(40));
        var root = Directory.CreateTempSubdirectory("alta-native-layout-");
        try
        {
            var project = root.CreateSubdirectory("Library").FullName;
            var catalog = root.CreateSubdirectory("catalog").FullName;
            var provider = new AltaSessionSelectionTests.GatedProvider();
            await using var host = await CodeAltaHost.CreateAsync(new CodeAltaHostOptions
            {
                GlobalRoot = catalog, CurrentProjectPath = project, HasInteractiveUi = true, ReadsUserHome = false, StartPlugins = false,
                ReviewOwnedCommandPermissions = true, EnableOwnedAsks = true, EnableOwnedUserInput = true,
                ConfigureModelProviders = registry => registry.RegisterOrReplace(provider.Descriptor, () => provider),
            }, timeout.Token);

            NativeWindow Open(bool initial)
            {
                var options = new DesktopLaunchOptions(root.FullName, catalog, new(project, root.FullName, null, null))
                {
                    UseAvalonia = true, Projects = initial ? [project] : [],
                };
                var window = new NativeWindow(options);
                window.Show();
                window.OnReady(host, new(), new(), "offline");
                return window;
            }

            async Task WaitAsync(NativeWindow window)
            {
                while (!window.MainPane.Ready)
                {
                    var error = window.MainPane.FindControl<SelectableTextBlock>("Problem")!;
                    if (error.IsEffectivelyVisible) Assert.Fail(error.Text!);
                    await Task.Delay(20, timeout.Token);
                }
            }

            static TextBox Prompt(WorkspacePane pane) => pane.FindControl<TextBox>("Prompt")!;
            static void OpenChat(WorkspacePane pane) =>
                pane.FindControl<Button>("ChatsButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            var original = Open(initial: true);
            string? projectId;
            try
            {
                await WaitAsync(original);
                original.Customize("Primary", 1);
                projectId = original.MainPane.Snapshot().Tabs.Single().ProjectId;
                Assert.IsNotNull(projectId);

                original.MainPane.Split(true);
                Assert.IsNotNull(original.Secondary);
                OpenChat(original.MainPane);
                Assert.AreSame(original.Secondary, original.Active);
                Assert.AreEqual(1, original.Secondary.Snapshot().Active);
                Prompt(original.Secondary).Text = "confidential draft on the right";
                Prompt(original.MainPane).Text = "confidential draft on the left";

                var otherPane = original.NewWorkspace();
                var detached = (NativeWindow)TopLevel.GetTopLevel(otherPane)!;
                detached.Customize("Notes", 4);
                OpenChat(otherPane);
                Prompt(otherPane).Text = "confidential detached draft";
                Assert.AreEqual(3, original.AllPanes.Count());
            }
            finally
            {
                await original.OnStoppingAsync();
                original.Close();
            }

            var path = Path.Combine(host.CatalogOptions.StateRoot, NativeLayout.FileName);
            var contents = await File.ReadAllTextAsync(path, timeout.Token);
            Assert.IsFalse(contents.Contains("confidential", StringComparison.Ordinal));
            var layout = NativeLayout.Read(host.CatalogOptions.StateRoot);
            Assert.IsNotNull(layout);
            Assert.AreEqual(2, layout.Windows.Length);
            Assert.IsTrue(layout.Windows[0].SideBySide);
            Assert.IsTrue(layout.Windows[0].SecondActive);
            Assert.AreEqual(1, layout.Windows[0].Second!.Active);
            Assert.AreEqual(4, layout.Windows[1].Color);

            var reopened = Open(initial: false);
            try
            {
                await WaitAsync(reopened);
                Assert.AreEqual("Primary · CodeAlta", reopened.Title);
                Assert.AreEqual(3, reopened.AllPanes.Count());
                Assert.IsNotNull(reopened.Secondary);
                Assert.AreSame(reopened.Secondary, reopened.Active);
                Assert.AreEqual(projectId, reopened.MainPane.Snapshot().Tabs.Single().ProjectId);
                var split = reopened.Secondary.Snapshot();
                Assert.AreEqual(2, split.Tabs.Length);
                Assert.AreEqual(projectId, split.Tabs[0].ProjectId);
                Assert.AreEqual(1, split.Active);
                Assert.IsNull(split.Tabs[split.Active].ProjectId);
                var detached = reopened.AllPanes.Select(TopLevel.GetTopLevel).OfType<NativeWindow>().Single(w => w != reopened);
                Assert.AreEqual("Notes · CodeAlta", detached.Title);
                Assert.IsTrue(reopened.AllPanes.All(pane => string.IsNullOrEmpty(Prompt(pane).Text)));
                Assert.AreEqual(0, provider.Turns.Count);

                detached.Close();
                while (detached.IsVisible) await Task.Delay(20, timeout.Token);
                Assert.AreEqual(2, reopened.AllPanes.Count());
            }
            finally
            {
                await reopened.OnStoppingAsync();
                reopened.Close();
            }
            Assert.AreEqual(1, NativeLayout.Read(host.CatalogOptions.StateRoot)!.Windows.Length);
        }
        finally { root.Delete(recursive: true); }
    });

    [TestMethod]
    public Task ExplicitSpace_OpensTheRequestedDraftEvenIfTheSameProjectWasActive() => NativeUiTest.RunAsync(async () =>
    {
        using var timeout = new CancellationTokenSource(TestTime.Seconds(35));
        var root = Directory.CreateTempSubdirectory("alta-layout-space-");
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
                var project = await host.ProjectCatalog.GetByPathAsync(folder, timeout.Token);
                Assert.IsNotNull(project);
                var other = await host.SpaceCatalog.CreateAsync("Another", cancellationToken: timeout.Token);
                Assert.IsNotNull(other.Space);
                var id = other.Space.Id;
                Assert.IsTrue((await host.SpaceCatalog.AssignAsync(project.Id, [id], null, timeout.Token)).Succeeded);
                var left = new SavedPane(0, [new(project.Id, null, id)]);
                new NativeLayout(1, [new(null, 0, id, 0, 0, 1240, 740, false, false, .5, false, left, null)]).Write(catalog);
                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    var window = new NativeWindow(launch);
                    window.Show();
                    try
                    {
                        window.OnReady(host, config, login, epoch, services);
                        while (!window.MainPane.Ready) await Task.Delay(20, timeout.Token);
                        Assert.AreEqual("work", window.SpaceId);
                        var pane = window.Active.Snapshot();
                        Assert.AreEqual(2, pane.Tabs.Length);
                        Assert.AreEqual(id, pane.Tabs[0].SpaceId);
                        Assert.AreEqual("work", pane.Tabs[pane.Active].SpaceId);
                        Assert.AreEqual(project.Id, pane.Tabs[pane.Active].ProjectId);
                    }
                    finally
                    {
                        await window.OnStoppingAsync();
                        window.Close();
                    }
                });
            }, timeout.Token);
        }
        finally { root.Delete(recursive: true); }
    });

    [TestMethod]
    public void Read_RejectsMalformedOversizedAndUnsupportedLayouts()
    {
        var root = Directory.CreateTempSubdirectory("alta-layout-invalid-");
        try
        {
            var path = Path.Combine(root.FullName, NativeLayout.FileName);
            NativeLayout? Read() => NativeLayout.Read(root.FullName);
            Assert.IsNull(Read());
            foreach (var malformed in new[] { "{", "null", "{}", "{\"Version\":1,\"Windows\":[null]}", new string(' ', 1048577) })
            {
                File.WriteAllText(path, malformed);
                Assert.IsNull(Read());
            }
            var tab = new SavedTab(null, null, null);
            var window = new SavedWindow(null, 0, null, 0, 0, 920, 600, false, false, .5, false, new(0, [tab]), null);
            var valid = new NativeLayout(1, [window]);
            valid.Write(root.FullName);
            Assert.IsNotNull(Read());
            foreach (var layout in new[]
            {
                valid with { Version = 2 },
                valid with { Windows = [] },
                valid with { Windows = [window with { Width = -1 }] },
                valid with { Windows = [window with { First = null! }] },
                valid with { Windows = [window with { Second = new(0, [null!]) }] },
                valid with { Windows = [window with { First = new(0, [.. Enumerable.Repeat(tab, NativeLayout.MaximumTabs + 1)]) }] },
                valid with { Windows = [.. Enumerable.Repeat(window, NativeLayout.MaximumWindows + 1)] },
            })
            {
                layout.Write(root.FullName);
                Assert.IsNull(Read());
            }
        }
        finally { root.Delete(recursive: true); }
    }
}
