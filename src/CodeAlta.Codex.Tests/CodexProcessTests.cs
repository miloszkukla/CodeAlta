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
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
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
            Assert.IsTrue(models.Data.Length > 0);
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

internal sealed class FakeCodex : IDisposable
{
    internal string Directory { get; } = Path.Combine(Path.GetTempPath(), "codealta codex fake " + Guid.NewGuid().ToString("N"));
    internal CodexProcessOptions Options { get; }
    internal int Pid => int.Parse(File.ReadAllText(Path.Combine(Directory, "pid")), System.Globalization.CultureInfo.InvariantCulture);
    internal FakeCodex(bool rejectInitialization = false)
    {
        System.IO.Directory.CreateDirectory(Directory);
        var executable = Path.Combine(Directory, "fake-codex");
        File.WriteAllText(executable, """
            #!/usr/bin/env python3
            import json, os, pathlib, sys
            home = pathlib.Path(__file__).parent
            (home / 'pid').write_text(str(os.getpid()))
            assert sys.argv[1:] == ['app-server']
            sys.stderr.write('x' * 100000)
            sys.stderr.flush()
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
                    print(json.dumps({'id':request['id'], 'result':{'requiresOpenaiAuth':False}}), flush=True)
            """.Replace("REJECT_INITIALIZATION", rejectInitialization ? "True" : "False", StringComparison.Ordinal) + "\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Options = new() { ExecutablePath = executable, CodexHome = Directory, WorkingDirectory = Directory };
    }
    public void Dispose() => System.IO.Directory.Delete(Directory, recursive: true);
}
