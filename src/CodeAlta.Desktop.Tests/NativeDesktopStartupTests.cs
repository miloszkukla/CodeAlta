using CodeAlta.Desktop.Native;
using CodeAlta.Hosting;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Desktop.Tests;

[TestClass]
public sealed class NativeDesktopStartupTests
{
    private static DesktopLaunchOptions? Parse(params string[] args) =>
        DesktopCommandLine.TryParse(args, _ => true, _ => false, out var options, out _) ? options : null;

    [TestMethod]
    public void Avalonia_IsOptInAndPreservesDesktopLaunchOptions()
    {
        Assert.IsFalse(Parse()!.UseAvalonia);
        var project = Path.GetFullPath(".");
        var launch = Parse("--dev", project, "--avalonia", "--space", "work", "--prompt", "--avalonia");
        Assert.IsNotNull(launch);
        Assert.IsTrue(launch.UseAvalonia);
        Assert.IsTrue(launch.Developer);
        Assert.AreEqual(Path.Combine(launch.CatalogRoot, "dev"), launch.StateRoot);
        Assert.AreEqual(project, launch.Owned.Project);
        Assert.AreEqual("work", launch.Spaces.Single());
        Assert.AreEqual("--avalonia", launch.Prompt);
        Assert.IsFalse(Parse("--prompt", "--avalonia")!.UseAvalonia);
        Assert.IsFalse(Parse("--", "--avalonia")!.UseAvalonia);
        Assert.IsNull(Parse("--avalonia", "--avalonia"));
        Assert.IsNull(Parse("--avalonia", "--exit"));
        Assert.AreEqual(0, Parse("--avalonia", "--mcp-port", "0")!.McpPort);
        Assert.AreEqual("localhost", Parse("--mcp-host", "localhost", "--avalonia")!.McpHost);
        Assert.AreEqual("codealta://session/new", Parse("--avalonia", "codealta://session/new")!.DeepLinkUrl);
    }

    [TestMethod]
    public void Avalonia_RefusesABusyProfileBeforeStartingTheWindow()
    {
        var folder = Directory.CreateTempSubdirectory("alta-native-");
        try
        {
            var launch = Parse("--avalonia", "--profile", folder.FullName)!;
            var profile = CodeAltaInstanceProfile.Create(folder.FullName, developer: false);
            using var guard = CodeAltaSingleInstanceGuard.Acquire(profile.LockFilePath);
            Assert.ThrowsExactly<CodeAltaAlreadyRunningException>(() => NativeDesktop.Run(launch));
            Assert.IsFalse(Directory.Exists(launch.DataRoot));
        }
        finally { folder.Delete(recursive: true); }
    }

    [TestMethod]
    public async Task Host_OpensRequestedProjectsWithReviewAndTheProfilesOwnConfiguration()
    {
        var folder = Directory.CreateTempSubdirectory("alta-native-");
        try
        {
            string NewFolder(string name) => folder.CreateSubdirectory(name).FullName;
            var catalog = NewFolder("catalog");
            var first = NewFolder("first");
            var second = NewFolder("second");
            var launch = new DesktopLaunchOptions(NewFolder("data"), catalog,
                new(first, NewFolder("home"), folder.FullName, NewFolder("builtin")))
            {
                UseAvalonia = true, Projects = [first, second], Spaces = ["work"],
            };
            await File.WriteAllTextAsync(Path.Combine(catalog, "config.toml"), "[providers]");
            var profile = CodeAltaInstanceProfile.Create(catalog, developer: false);
            using var guard = CodeAltaSingleInstanceGuard.Acquire(profile.LockFilePath);
            await NativeDesktopHost.RunAsync(launch, guard, async (host, config, login, epoch, services) =>
            {
                Assert.AreEqual(catalog, host.CatalogOptions.StateRoot);
                Assert.AreEqual(first, host.CurrentProject.ProjectPath);
                foreach (var path in launch.Projects)
                {
                    var project = await host.ProjectCatalog.GetByPathAsync(path);
                    Assert.IsNotNull(project);
                    CollectionAssert.Contains(project.Spaces, "work");
                }
                Assert.IsNotNull(host.Commands.SessionTools);
                Assert.IsTrue(host.Commands.Asks.Enabled);
                Assert.AreEqual(SessionPermissionPolicy.Review, host.RuntimeService.GetPermissionPolicy("new-session"));
                Assert.AreEqual("ok", config.Read(new(epoch)).Status);
                Assert.AreEqual("stale_epoch", config.Read(new("old")).Status);
                Assert.IsNotNull(login);
                Assert.IsNull(services.Remote);
                Assert.IsFalse(services.Mcp.Status.Enabled);
                Assert.IsNotNull(services.Automations);
                var workspace = await new NativeSessions(host).LoadAsync(CancellationToken.None);
                Assert.AreEqual("work", services.InitialSpaceId);
                Assert.AreEqual(2, workspace.InSpace("work").Projects.Count);
                Assert.IsEmpty(workspace.InSpace("other").Projects);
                var work = services.Work("work");
                var id = workspace.Projects.Single(p => p.Folder == first).Id;
                await File.WriteAllTextAsync(Path.Combine(first, "plan.md"), "A line to review.\n");
                var comment = await work.Reviews.AddAsync(new(epoch, id, first, "file", "plan.md", "new", 1, 1, "Please clarify.", null), default);
                Assert.AreEqual("ok", comment.Status, comment.Message);
                var fromAnotherWindow = await services.Work("work").Reviews.ListAsync(new(epoch, id, null, null, null, false), default);
                Assert.AreEqual("Please clarify.", fromAnotherWindow.Threads.Single().Body);
                Assert.AreEqual("A line to review.", fromAnotherWindow.Threads.Single().Anchor);
                Assert.AreEqual("ok", (await work.Workflows.ScriptsAsync(new(epoch, id), default)).Status);
                Assert.AreEqual("stale_epoch", work.Workflows.Runs(new("old")).Status);

                await services.Mcp.SetEnabledAsync(true);
                Assert.IsNotNull(services.Mcp.Status.Url, services.Mcp.Status.Error);
                Assert.IsTrue(new Uri(services.Mcp.Status.Url).IsLoopback);
                await services.Mcp.SetEnabledAsync(false);
                Assert.IsFalse(services.Mcp.Status.Enabled);
                Assert.IsNull(services.Mcp.Status.Url);
            }, CancellationToken.None);
        }
        finally { folder.Delete(recursive: true); }
    }
}
