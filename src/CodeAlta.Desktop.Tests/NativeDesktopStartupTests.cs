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
        Assert.IsNull(Parse("--avalonia", "--mcp-port", "0"));
        Assert.IsNull(Parse("--mcp-host", "localhost", "--avalonia"));
        Assert.IsNull(Parse("--avalonia", "codealta://session/new"));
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
            await NativeDesktopHost.RunAsync(launch, guard, async (host, config, login, epoch) =>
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
            }, CancellationToken.None);
        }
        finally { folder.Delete(recursive: true); }
    }
}
