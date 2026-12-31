using System.Diagnostics;
using System.Text.Json;
using CodeAlta.Codex;

namespace CodeAlta.Codex.Tests;

[TestClass]
public sealed class CodexProcessTests
{
    [TestMethod]
    public async Task OwnedProcess_HandshakesDrainsStderrAndExitsOnDisposal()
    {
        if (OperatingSystem.IsWindows()) { Assert.Inconclusive("The fake executable uses a Unix shebang."); return; }
        using var executable = new FakeCodex();
        var client = await CodexClient.ConnectAsync(executable.Options, new(), Initialization());
        using var process = Process.GetProcessById(executable.Pid);
        var account = await client.AccountReadAsync(new());
        Assert.IsFalse(account.RequiresOpenaiAuth);
        using var trace = JsonDocument.Parse(File.ReadAllText(Path.Combine(executable.Directory, "trace.json")));
        CollectionAssert.AreEqual(new[] { "initialize", "initialized", "account/read" }, trace.RootElement.EnumerateArray().Select(e => e.GetString()).ToArray());
        await client.DisposeAsync();
        await process.WaitForExitAsync().WithinAsync(TestTime.Seconds(5));
        Assert.IsTrue(process.HasExited);
    }

    [TestMethod]
    public async Task FailedHandshake_TerminatesOwnedProcess()
    {
        if (OperatingSystem.IsWindows()) { Assert.Inconclusive("The fake executable uses a Unix shebang."); return; }
        using var executable = new FakeCodex(rejectInitialization: true);
        var error = await Assert.ThrowsExactlyAsync<CodexRpcException>(() => CodexClient.ConnectAsync(executable.Options, new(), Initialization()));
        Assert.AreEqual(-32000L, error.Code);
        try { using var process = Process.GetProcessById(executable.Pid); Assert.IsTrue(process.HasExited); }
        catch (ArgumentException) { /* The process has already been reaped. */ }
    }

    [TestMethod]
    public async Task ConcurrentDisposal_TerminatesNativeDescendantsBeforeClosingStdin()
    {
        if (OperatingSystem.IsWindows()) { Assert.Inconclusive("The fake executable uses a Unix shebang."); return; }
        using var executable = new FakeCodex(spawnChild: true);
        var client = await CodexClient.ConnectAsync(executable.Options, new(), Initialization());
        using var parent = Process.GetProcessById(executable.Pid);
        using var child = Process.GetProcessById(int.Parse(File.ReadAllText(Path.Combine(executable.Directory, "child-pid")), System.Globalization.CultureInfo.InvariantCulture));
        try
        {
            Assert.IsFalse(child.HasTerminated());
            await Task.WhenAll(client.DisposeAsync().AsTask(), client.DisposeAsync().AsTask()).WithinAsync(TestTime.Seconds(15));
            await parent.WaitForExitAsync().WithinAsync(TestTime.Seconds(5));
            await child.WaitForTerminationAsync();
            Assert.IsTrue(parent.HasExited);
            Assert.IsTrue(child.HasTerminated(), "Closing stdin must not let the native parent exit before its owned descendants are terminated.");
        }
        finally
        {
            // A failed regression must not leave either recorded task-owned process running.
            if (!child.HasTerminated()) child.Kill(entireProcessTree: true);
            if (!parent.HasExited) parent.Kill(entireProcessTree: true);
            await child.WaitForTerminationAsync();
            await parent.WaitForExitAsync().WithinAsync(TestTime.Seconds(5));
            await client.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task CapturedNativeDescendant_IsTerminatedAfterItsWrapperExits()
    {
        if (!OperatingSystem.IsLinux()) { Assert.Inconclusive("Retained pidfd ownership is Linux-specific."); return; }
        using var executable = new FakeCodex(spawnNestedChild: true);
        var client = await CodexClient.ConnectAsync(executable.Options, new(), Initialization());
        using var wrapper = Process.GetProcessById(int.Parse(File.ReadAllText(Path.Combine(executable.Directory, "wrapper-pid")), System.Globalization.CultureInfo.InvariantCulture));
        using var leaf = Process.GetProcessById(int.Parse(File.ReadAllText(Path.Combine(executable.Directory, "leaf-pid")), System.Globalization.CultureInfo.InvariantCulture));
        using var unrelated = Process.Start(new ProcessStartInfo("/usr/bin/sleep", "600") { UseShellExecute = false })!;
        try
        {
            client.CaptureOwnedDescendants();
            wrapper.Kill();
            await client.AccountReadAsync(new());
            await wrapper.WaitForExitAsync().WithinAsync(TestTime.Seconds(5));
            Assert.IsFalse(leaf.HasTerminated());
            await Task.WhenAll(client.DisposeAsync().AsTask(), client.DisposeAsync().AsTask()).WithinAsync(TestTime.Seconds(15));
            await leaf.WaitForTerminationAsync();
            Assert.IsTrue(leaf.HasTerminated(), "A captured leaf remains owned after its native wrapper reparents it.");
            Assert.IsFalse(unrelated.HasTerminated(), "Cleanup must leave an unrelated process alive.");
        }
        finally
        {
            if (!leaf.HasTerminated()) leaf.Kill();
            if (!wrapper.HasExited) wrapper.Kill();
            if (!unrelated.HasExited) unrelated.Kill();
            await leaf.WaitForTerminationAsync();
            await unrelated.WaitForExitAsync().WithinAsync(TestTime.Seconds(5));
            await client.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task CompletedNativeDescendant_ReleasesItsRetainedPidfdOnTheNextCensus()
    {
        if (!OperatingSystem.IsLinux()) { Assert.Inconclusive("Retained pidfd ownership is Linux-specific."); return; }
        using var executable = new FakeCodex(spawnChild: true);
        await using var client = await CodexClient.ConnectAsync(executable.Options, new(), Initialization());
        var initial = CountPidfds();
        client.CaptureOwnedDescendants();
        Assert.AreEqual(initial + 1, CountPidfds(), "The live child must have one retained ownership descriptor.");
        using (var child = Process.GetProcessById(int.Parse(File.ReadAllText(Path.Combine(executable.Directory, "child-pid")), System.Globalization.CultureInfo.InvariantCulture)))
        {
            File.WriteAllText(Path.Combine(executable.Directory, "reap-child"), "");
            child.Kill();
            await client.AccountReadAsync(new());
            await child.WaitForExitAsync().WithinAsync(TestTime.Seconds(5));
        }
        client.CaptureOwnedDescendants();
        Assert.AreEqual(initial, CountPidfds(), "Exited native commands must not accumulate pidfds over a long session.");
    }

    private static int CountPidfds() => Directory.EnumerateFiles("/proc/self/fd").Count(path => new FileInfo(path).LinkTarget == "anon_inode:[pidfd]");

    [TestMethod]
    public async Task InstalledCli_HandshakesWithoutStartingATurn()
    {
        var executable = Environment.GetEnvironmentVariable("CODEALTA_TEST_CODEX_PATH");
        if (string.IsNullOrWhiteSpace(executable)) { Assert.Inconclusive("Set CODEALTA_TEST_CODEX_PATH to run the installed-CLI handshake smoke test."); return; }
        var home = Path.Combine(Path.GetTempPath(), "codealta-codex-smoke-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        try
        {
            await using var client = await CodexClient.ConnectAsync(new() { ExecutablePath = executable, CodexHome = home, WorkingDirectory = home }, new(), Initialization());
            var models = await client.ModelListAsync(new());
            Assert.IsTrue(models.Data.Count > 0);
            Assert.IsTrue(models.Data.All(model => !string.IsNullOrWhiteSpace(model.Id) && !string.IsNullOrWhiteSpace(model.ModelValue)));
        }
        finally { Directory.Delete(home, recursive: true); }
    }

    [TestMethod]
    public async Task InvalidOptions_AreRejectedBeforeProcessLaunch()
    {
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => CodexClient.ConnectAsync(new() { ExecutablePath = "codex" }, new(), Initialization()));
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => CodexClient.ConnectAsync(new() { ExecutablePath = Path.GetFullPath("missing-codex") }, new() { IncomingMessageCapacity = 0 }, Initialization()));
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => CodexClient.ConnectAsync(new() { ExecutablePath = Path.GetFullPath("missing-codex") }, new() { RequestTimeout = TimeSpan.Zero }, Initialization()));
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => CodexClient.ConnectAsync(new() { ExecutablePath = Path.GetFullPath("missing-codex") }, new() { MaximumFrameBytes = 0 }, Initialization()));
    }

    private static InitializeParams Initialization() => new() { ClientInfo = new() { Name = "codealta_protocol_test", Version = "1" }, Capabilities = new() { ExperimentalApi = true } };
}

// On Linux, Process.WaitForExitAsync on a non-child can wait for its PID to disappear. A native
// grandchild may be adopted by a container's PID 1 that never reaps it. Check the kernel's exit
// state independently of the pidfd used by CodexLinuxProcessTree. A stopped process is still alive.
internal static class NativeProcessExit
{
    internal static bool HasTerminated(this Process process)
    {
        if (process.HasExited) return true;
        if (!OperatingSystem.IsLinux()) return false;
        try
        {
            var stat = File.ReadAllText($"/proc/{process.Id}/stat");
            return stat[stat.LastIndexOf(')') + 2] == 'Z';
        }
        catch (IOException) when (process.HasExited)
        {
            return true; // Reaped between the two observations.
        }
    }

    internal static async Task WaitForTerminationAsync(this Process process)
    {
        if (!OperatingSystem.IsLinux())
        {
            await process.WaitForExitAsync().WithinAsync(TestTime.Seconds(5));
            return;
        }
        using var deadline = new CancellationTokenSource(TestTime.Seconds(5));
        try
        {
            while (!process.HasTerminated()) await Task.Delay(10, deadline.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            Assert.Fail($"Native process {process.Id} was still alive after shutdown.");
        }
    }
}

internal sealed class FakeCodex : IDisposable
{
    internal string Directory { get; } = Path.Combine(Path.GetTempPath(), "codealta codex fake " + Guid.NewGuid().ToString("N"));
    internal CodexProcessOptions Options { get; }
    internal int Pid => int.Parse(File.ReadAllText(Path.Combine(Directory, "pid")), System.Globalization.CultureInfo.InvariantCulture);
    internal FakeCodex(bool rejectInitialization = false, bool spawnChild = false, bool spawnNestedChild = false)
    {
        System.IO.Directory.CreateDirectory(Directory);
        var executable = Path.Combine(Directory, "fake-codex");
        File.WriteAllText(executable, """
            #!/usr/bin/env python3
            import json, os, pathlib, subprocess, sys
            home = pathlib.Path(__file__).parent
            (home / 'pid').write_text(str(os.getpid()))
            assert sys.argv[1:] == ['app-server']
            sys.stderr.write('x' * 100000)
            sys.stderr.flush()
            if SPAWN_CHILD:
                child = subprocess.Popen([sys.executable, '-c', 'import time; time.sleep(600)'], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
                (home / 'child-pid').write_text(str(child.pid))
            if SPAWN_NESTED:
                script = 'import os, pathlib, subprocess, sys, time; home = pathlib.Path(sys.argv[1]); leaf = subprocess.Popen([sys.executable, "-c", "import time; time.sleep(600)"], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL); temporary = home / "leaf-pid.tmp"; temporary.write_text(str(leaf.pid)); temporary.replace(home / "leaf-pid"); time.sleep(600)'
                wrapper = subprocess.Popen([sys.executable, '-c', script, str(home)], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
                (home / 'wrapper-pid').write_text(str(wrapper.pid))
                import time
                while not (home / 'leaf-pid').exists(): time.sleep(0.01)
            calls = []
            for line in sys.stdin:
                request = json.loads(line)
                method = request['method']
                calls.append(method)
                (home / 'trace.json').write_text(json.dumps(calls))
                if method == 'initialize':
                    if REJECT_INITIALIZATION:
                        print(json.dumps({'id':request['id'], 'error':{'code':-32000, 'message':'rejected'}}), flush=True)
                    else:
                        print(json.dumps({'id':request['id'], 'result':{'userAgent':'fake', 'codexHome':str(home), 'platformFamily':'unix', 'platformOs':'linux'}}), flush=True)
                elif method == 'account/read':
                    assert calls[:2] == ['initialize', 'initialized']
                    if SPAWN_NESTED: wrapper.wait(timeout=5)
                    if SPAWN_CHILD and (home / 'reap-child').exists(): child.wait(timeout=5)
                    print(json.dumps({'id':request['id'], 'result':{'requiresOpenaiAuth':False}}), flush=True)
            """.Replace("REJECT_INITIALIZATION", rejectInitialization ? "True" : "False", StringComparison.Ordinal).Replace("SPAWN_CHILD", spawnChild ? "True" : "False", StringComparison.Ordinal).Replace("SPAWN_NESTED", spawnNestedChild ? "True" : "False", StringComparison.Ordinal) + "\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Options = new() { ExecutablePath = executable, CodexHome = Directory, WorkingDirectory = Directory };
    }
    public void Dispose() => System.IO.Directory.Delete(Directory, recursive: true);
}
