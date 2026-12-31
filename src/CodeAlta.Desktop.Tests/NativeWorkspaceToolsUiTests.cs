using System.Collections.Frozen;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Interactivity;
using CodeAlta.Desktop.Native;
using CodeAlta.Orchestration.Hosting;

namespace CodeAlta.Desktop.Tests;

[TestClass]
[DoNotParallelize]
public sealed class NativeWorkspaceToolsUiTests
{
    [TestMethod]
    public Task Files_PreservesAnEditAcrossProjectSwitchesAndWritesOnlyTheSelectedFile()
        => WithToolsAsync(async (tools, host, project) =>
        {
            var other = Path.Combine(Path.GetDirectoryName(project)!, "other");
            Directory.CreateDirectory(other);
            var secondProject = await host.ProjectCatalog.UpsertFromPathAsync(other);
            var first = Path.Combine(project, "file.txt");
            var second = Path.Combine(other, "file.txt");
            await File.WriteAllTextAsync(first, "one");
            await File.WriteAllTextAsync(second, "two");
            var entries = tools.FindControl<ListBox>("Entries")!;
            var editor = tools.FindControl<TextBox>("Editor")!;
            var save = tools.FindControl<Button>("Save")!;
            var id = (await host.ProjectCatalog.UpsertFromPathAsync(project)).Id;

            await OpenAsync(id, "one");
            editor.Text = "unsaved";
            Assert.IsTrue(tools.HasUnsavedChanges);
            await OpenAsync(secondProject.Id, "two");
            Assert.IsFalse(save.IsEnabled);
            await OpenAsync(id, "unsaved");
            Assert.IsTrue(save.IsEnabled);
            save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var status = tools.FindControl<TextBlock>("FileStatus")!;
            await ChangedAsync(status, () => status.Text == "Saved");
            Assert.IsFalse(tools.HasUnsavedChanges);
            Assert.AreEqual("unsaved", await File.ReadAllTextAsync(first));
            Assert.AreEqual("two", await File.ReadAllTextAsync(second));

            async Task OpenAsync(string projectId, string expected)
            {
                tools.Open(host, projectId, "Files", null);
                var place = tools.FindControl<TextBlock>("Place")!;
                await ChangedAsync(place, () => place.Text == (projectId == id ? project : other));
                await ChangedAsync(entries, () => entries.Items.OfType<FileEntry>().Any(file => file.Path == "file.txt"));
                entries.SelectedItem = entries.Items.OfType<FileEntry>().Single(file => file.Path == "file.txt");
                await ChangedAsync(editor, () => editor.Text == expected);
            }
        });

    [TestMethod]
    public Task Patch_ColorsTheDiffWithoutChangingItsTextAndFallsBackForLongFiles()
        => NativeUiTest.RunAsync(() =>
        {
            const string diff = "--- a/text\n+++ b/text\n@@ -1 +1 @@\n-old\n+new\n";
            var block = new SelectableTextBlock();
            WorkspaceTools.RenderPatch(block, diff);
            var lines = block.Inlines!.OfType<Run>().ToArray();
            Assert.AreEqual(diff, string.Concat(lines.Select(line => line.Text)));
            Assert.AreNotEqual(lines[0].Foreground, lines[2].Foreground);
            Assert.AreNotEqual(lines[3].Foreground, lines[4].Foreground);
            var large = diff + new string('\n', 1001);
            WorkspaceTools.RenderPatch(block, large);
            Assert.AreEqual(large, block.Text);
            WorkspaceTools.RenderPatch(block, null);
            Assert.IsNull(block.Text);
            return Task.CompletedTask;
        });

    [TestMethod]
    public Task Tabs_NonRepositoryShowsAnExplanationAndOpeningTerminalDoesNotStartAShell()
        => WithToolsAsync(async (tools, host, project) =>
        {
            var id = (await host.ProjectCatalog.UpsertFromPathAsync(project)).Id;
            tools.Open(host, id, "Git", null);
            var status = tools.FindControl<TextBlock>("GitStatus")!;
            await ChangedAsync(status, () => status.Text == "This project is outside a Git repository.");
            var tabs = tools.FindControl<TabControl>("Tools")!;
            Assert.AreEqual(1, tabs.SelectedIndex);
            tabs.SelectedIndex = 2;
            Assert.IsFalse(tools.HasRunningTerminals);
            Assert.IsTrue(tools.FindControl<Button>("StartShell")!.IsEnabled);
            var closed = false;
            tools.CloseRequested += () => closed = true;
            tools.FindControl<Button>("CloseButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.IsTrue(closed);
        });

    private static async Task ChangedAsync(AvaloniaObject item, Func<bool> ready)
    {
        if (ready()) return;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Changed(object? sender, AvaloniaPropertyChangedEventArgs args)
        {
            if (ready()) done.TrySetResult();
        }
        item.PropertyChanged += Changed;
        try { await done.Task.WithinAsync(TestTime.Seconds(10)); }
        finally { item.PropertyChanged -= Changed; }
    }

    private static async Task WithToolsAsync(Func<WorkspaceTools, CodeAltaHost, string, Task> test)
    {
        var root = Directory.CreateTempSubdirectory("alta-native-tools-");
        try
        {
            string Folder(string name) => root.CreateSubdirectory(name).FullName;
            var project = Folder("project");
            await using var host = await CodeAltaHost.CreateAsync(new CodeAltaHostOptions
            {
                CurrentProjectPath = project, GlobalRoot = Folder("catalog"), DiscoveryScope = new(Folder("home"), root.FullName),
                BuiltInSkillRoot = Folder("skills"), StartPlugins = false, IsHeadless = true, OwnsLogging = false,
                PluginEnvironment = FrozenDictionary<string, string?>.Empty,
            });
            await NativeUiTest.RunAsync(async () =>
            {
                var tools = new WorkspaceTools();
                var window = new Window { Width = 900, Height = 640, Content = tools };
                window.Show();
                try { await test(tools, host, project); }
                finally
                {
                    await tools.ShutDownAsync();
                    window.Close();
                }
            });
        }
        finally { root.Delete(recursive: true); }
    }
}
