using System.Diagnostics;
using System.Globalization;
using CodeAlta.Agent.Runtime;

namespace CodeAlta.Agent.Codex.Tests;

[TestClass]
public sealed class CodexShutdownProcessRaceTests
{
    [TestMethod]
    public async Task TerminalBornAfterInitialShutdownCensus_RemainsOwnedAfterItsWrapperIsReaped()
    {
        if (!OperatingSystem.IsLinux()) { Assert.Inconclusive("The descendant census and retained pidfd regression is Linux-specific."); return; }
        if (!File.Exists("/usr/bin/python3")) { Assert.Inconclusive("The deterministic fake app-server requires /usr/bin/python3."); return; }
        using var executable = new ShutdownRaceServer();
        using var unrelated = StartUnrelatedProcess();
        var provider = new CodexModelProviderRuntime(new()
        {
            ProviderKey = "shutdown-race", Command = executable.Executable, CodexHome = executable.Home,
            DefaultModelId = "test-model", ControlTimeout = TimeSpan.FromSeconds(10),
        });
        var runtime = new AgentRuntime(new("shutdown-race"), "Native shutdown process race", new()
        {
            StateRootPath = Path.Combine(executable.Home, "state"),
            Providers = [new() { Provider = provider.RuntimeDescriptor, TurnExecutor = provider.CreateTurnExecutor() }],
        });
        IAgentSession? session = null;
        Process? root = null;
        Process? wrapper = null;
        Process? leaf = null;
        Task? shutdown = null;
        try
        {
            session = await runtime.CreateSessionAsync(new() { ProviderKey = "shutdown-race", Model = "test-model", WorkingDirectory = executable.Home,
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.Deny)) });
            await session.SendAsync(new() { Input = AgentInput.Text("establish the native binding") }).WaitAsync(TimeSpan.FromSeconds(10));
            root = await executable.ReadProcessAsync("server-pid");
            Assert.IsFalse(File.Exists(executable.FilePath("wrapper-pid")));
            Assert.AreEqual(1, executable.TurnStarts);
            executable.Release("shutdown-armed");

            shutdown = provider.StopAsync();
            await executable.WaitForFileAsync("shutdown-read-entered");
            Assert.IsFalse(File.Exists(executable.FilePath("leaf-pid")), "The leaf must not exist until after the owner's initial shutdown census.");
            executable.Release("allow-spawn");
            await executable.WaitForFileAsync("termination-entered");
            wrapper = await executable.ReadProcessAsync("wrapper-pid");
            leaf = await executable.ReadProcessAsync("leaf-pid");
            Assert.AreEqual(root.Id, ParentPid(wrapper.Id));
            Assert.AreEqual(wrapper.Id, ParentPid(leaf.Id));
            Assert.IsFalse(leaf.HasExited);
            Assert.AreEqual("root-thread:owned-terminal", File.ReadAllText(executable.FilePath("termination-identity")));
            executable.Release("allow-native-termination");

            await shutdown.WaitAsync(TimeSpan.FromSeconds(20));
            await root.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await wrapper.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            try { await leaf.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (TimeoutException) { Assert.Fail("Explicit owner shutdown left the fixture-owned late leaf alive after its wrapper was reaped."); }

            Assert.IsTrue(File.Exists(executable.FilePath("wrapper-reaped")), "Native termination must reap only the wrapper before owner process disposal.");
            Assert.IsTrue(File.Exists(executable.FilePath("empty-terminal-list")));
            Assert.IsTrue(leaf.HasExited, "Explicit owner shutdown must terminate the leaf born after the initial census, even after native wrapper termination reparents it.");
            Assert.IsFalse(unrelated.HasExited, "The root owner must preserve a process outside its native ancestry.");
            Assert.AreEqual(1, executable.TurnStarts);
        }
        catch (Exception error)
        {
            Console.WriteLine(error);
            if (File.Exists(executable.FilePath("methods"))) Console.WriteLine(File.ReadAllText(executable.FilePath("methods")));
            throw;
        }
        finally
        {
            executable.Release("allow-spawn");
            executable.Release("allow-native-termination");
            if (shutdown is not null)
            {
                try { await shutdown.WaitAsync(TimeSpan.FromSeconds(20)); }
                catch (Exception error) when (error is AgentDependencyRetentionException or IOException or TimeoutException) { }
            }
            // Only these exact fixture-owned PIDs are cleanup authority; never signal a process-name match.
            await StopAsync(leaf ?? executable.ReadExistingProcess("leaf-pid"));
            await StopAsync(wrapper ?? executable.ReadExistingProcess("wrapper-pid"));
            await StopAsync(root ?? executable.ReadExistingProcess("server-pid"));
            await StopAsync(unrelated);
            if (session is not null) await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            await runtime.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            await provider.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    private static Process StartUnrelatedProcess()
    {
        var start = new ProcessStartInfo("/usr/bin/python3") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("import time; time.sleep(600)");
        return Process.Start(start) ?? throw new IOException("The unrelated fixture process could not be started.");
    }

    private static int ParentPid(int pid)
    {
        var stat = File.ReadAllText($"/proc/{pid}/stat");
        var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return int.Parse(fields[1], CultureInfo.InvariantCulture);
    }

    private static async Task StopAsync(Process? process)
    {
        if (process is null) return;
        using (process)
        {
            if (!process.HasExited) process.Kill();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private sealed class ShutdownRaceServer : IDisposable
    {
        internal string Home { get; } = Directory.CreateTempSubdirectory("codealta-shutdown-race-").FullName;
        internal string Executable => FilePath("fake-codex");
        internal int TurnStarts => int.Parse(File.ReadAllText(FilePath("turn-starts")), CultureInfo.InvariantCulture);
        internal string FilePath(string name) => Path.Combine(Home, name);
        internal void Release(string gate) => File.WriteAllText(FilePath(gate), "");
        internal async Task WaitForFileAsync(string name)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!File.Exists(FilePath(name))) await Task.Delay(10, deadline.Token);
        }
        internal async Task<Process> ReadProcessAsync(string name)
        {
            await WaitForFileAsync(name);
            return Process.GetProcessById(int.Parse(File.ReadAllText(FilePath(name)), CultureInfo.InvariantCulture));
        }
        internal Process? ReadExistingProcess(string name)
        {
            if (!File.Exists(FilePath(name))) return null;
            try { return Process.GetProcessById(int.Parse(File.ReadAllText(FilePath(name)), CultureInfo.InvariantCulture)); }
            catch (ArgumentException) { return null; } // An already reaped fixture process needs no further signal.
        }

        internal ShutdownRaceServer()
        {
            File.WriteAllText(Executable, """
                #!/usr/bin/python3
                import json, os, pathlib, subprocess, sys, time
                home = pathlib.Path(__file__).parent
                (home / 'server-pid').write_text(str(os.getpid()))
                assert sys.argv[-1] == 'app-server'
                wrapper = None
                terminated = False
                turn_starts = 0
                def release_file(name):
                    temporary = home / (name + '.tmp')
                    temporary.write_text('')
                    temporary.replace(home / name)
                def wait_file(name):
                    limit = time.monotonic() + 15
                    while not (home / name).exists():
                        if time.monotonic() > limit: raise TimeoutError(name)
                        time.sleep(0.01)
                def reply(request, result):
                    print(json.dumps({'id': request['id'], 'result': result}), flush=True)
                def notify(method, parameters):
                    with (home / 'methods').open('a') as trace: trace.write('notify ' + method + '\n')
                    print(json.dumps({'method': method, 'params': parameters}), flush=True)
                def thread():
                    return {'id': 'root-thread', 'sessionId': 'native-session', 'cliVersion': '0.162.1',
                        'modelProvider': 'openai', 'cwd': str(home), 'createdAt': 100, 'updatedAt': 101,
                        'ephemeral': False, 'preview': '', 'projectId': None, 'source': 'appServer',
                        'status': {'type': 'idle'}, 'turns': [], 'canAcceptDirectInput': True}
                for line in sys.stdin:
                    request = json.loads(line)
                    method = request.get('method')
                    with (home / 'methods').open('a') as trace: trace.write(str(method) + '\n')
                    if method == 'initialize':
                        reply(request, {'userAgent': 'fake', 'codexHome': str(home), 'platformFamily': 'unix', 'platformOs': 'linux'})
                    elif method == 'initialized':
                        pass
                    elif method == 'account/read':
                        reply(request, {'requiresOpenaiAuth': False, 'account': None})
                    elif method in ('thread/start', 'thread/resume'):
                        reply(request, {'model': 'test-model', 'modelProvider': 'openai', 'cwd': str(home),
                            'approvalPolicy': 'never', 'approvalsReviewer': 'user', 'sandbox': {'type': 'readOnly'}, 'thread': thread()})
                    elif method == 'turn/start':
                        turn_starts += 1
                        (home / 'turn-starts').write_text(str(turn_starts))
                        turn = {'id': 'turn-1', 'status': 'inProgress', 'items': []}
                        reply(request, {'turn': turn})
                        notify('item/completed', {'threadId': 'root-thread', 'turnId': 'turn-1', 'completedAtMs': 101,
                            'item': {'type': 'agentMessage', 'id': 'answer', 'text': 'native binding established', 'phase': 'final_answer'}})
                        turn['status'] = 'completed'
                        notify('turn/completed', {'threadId': 'root-thread', 'turn': turn})
                    elif method == 'thread/read':
                        assert request['params']['threadId'] == 'root-thread'
                        if (home / 'shutdown-armed').exists() and wrapper is None:
                            release_file('shutdown-read-entered')
                            wait_file('allow-spawn')
                            code = 'import pathlib, subprocess, sys, time; home = pathlib.Path(sys.argv[1]); leaf = subprocess.Popen([sys.executable, "-c", "import time; time.sleep(600)"], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL); temporary = home / "leaf-pid.tmp"; temporary.write_text(str(leaf.pid)); temporary.replace(home / "leaf-pid"); time.sleep(600)'
                            wrapper = subprocess.Popen([sys.executable, '-c', code, str(home)], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
                            (home / 'wrapper-pid').write_text(str(wrapper.pid))
                            wait_file('leaf-pid')
                        reply(request, {'thread': thread()})
                    elif method in ('thread/list', 'thread/turns/list', 'thread/items/list'):
                        reply(request, {'data': [], 'nextCursor': None})
                    elif method == 'thread/backgroundTerminals/list':
                        assert request['params']['threadId'] == 'root-thread'
                        terminals = [] if terminated else [{'processId': 'owned-terminal', 'itemId': 'retained-command',
                            'command': 'fixture-owned wrapper', 'cwd': str(home), 'osPid': wrapper.pid if wrapper is not None else os.getpid()}]
                        if terminated: release_file('empty-terminal-list')
                        reply(request, {'data': terminals, 'nextCursor': None})
                    elif method == 'thread/backgroundTerminals/terminate':
                        assert request['params'] == {'threadId': 'root-thread', 'processId': 'owned-terminal'}
                        (home / 'termination-identity').write_text('root-thread:owned-terminal')
                        release_file('termination-entered')
                        wait_file('allow-native-termination')
                        wrapper.kill()
                        wrapper.wait(timeout=5)
                        release_file('wrapper-reaped')
                        terminated = True
                        reply(request, {'terminated': True})
                    elif method == 'turn/interrupt':
                        reply(request, {})
                    else:
                        print(json.dumps({'id': request.get('id'), 'error': {'code': -32601, 'message': 'Unscripted fixture method'}}), flush=True)
                """ + "\n");
            if (OperatingSystem.IsLinux()) File.SetUnixFileMode(Executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        public void Dispose() => Directory.Delete(Home, recursive: true);
    }
}
