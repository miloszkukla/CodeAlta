using CodeAlta.CodexAppServer;

namespace CodeAlta.Tests;

[TestClass]
public sealed class CodexNativeCommandTests
{
    [TestMethod]
    public void NativeWindowsPathSearch_SkipsShellLaunchersAndSelectsTheExecutable()
    {
        using var root = TestTempDirectory.Create();
        var shims = Directory.CreateDirectory(Path.Combine(root.Path, "npm")).FullName;
        var binaries = Directory.CreateDirectory(Path.Combine(root.Path, "bin")).FullName;
        foreach (var name in new[] { "codex", "codex.cmd", "codex.BAT" })
            File.WriteAllText(Path.Combine(shims, name), "");
        var executable = Path.Combine(binaries, "codex.exe");
        File.WriteAllText(executable, "");
        var path = string.Join(Path.PathSeparator, shims, binaries);

        Assert.AreEqual(executable, CodexAppServerCommand.ResolveExecutable("codex", path, nativeWindows: true));
        Assert.AreEqual(executable, CodexAppServerCommand.ResolveExecutable(Path.Combine(binaries, "codex"), path, nativeWindows: true));
        Assert.IsNull(CodexAppServerCommand.ResolveExecutable("codex.cmd", path, nativeWindows: true));
        Assert.IsNull(CodexAppServerCommand.ResolveExecutable(Path.Combine(shims, "codex.BAT"), path, nativeWindows: true));
        Assert.IsNull(CodexAppServerCommand.ResolveExecutable("codex", shims, nativeWindows: true));
    }
}
