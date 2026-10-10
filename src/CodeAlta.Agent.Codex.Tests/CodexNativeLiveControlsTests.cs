using System.Diagnostics;
using CodeAlta.Agent.Runtime;
using CodeAlta.Codex;

namespace CodeAlta.Agent.Codex.Tests;

/// <summary>Opt-in native interaction, turn-control and recovery acceptance.</summary>
[TestClass]
[DoNotParallelize]
public sealed class CodexNativeLiveControlsTests
{
    [TestMethod]
    [TestCategory("CodexLive")]
    public async Task Question_UsesTheOwnedNativeCallbackAndItsActualAnswer()
    {
        await using var live = await CodexNativeLiveFixture.StartAsync();
        var choice = "Blue-" + Guid.NewGuid().ToString("N")[..8];
        live.Question = (request, _) =>
        {
            Assert.AreEqual(live.Session.SessionId, request.SessionId);
            Assert.IsNotNull(request.RunId);
            var prompt = request.Form.Prompts.Single();
            Assert.IsTrue(prompt.Options!.Any(option => option.Label == choice));
            return Task.FromResult(new AgentUserInputResponse(new Dictionary<string, string> { [prompt.Id] = choice }));
        };

        var run = await live.SendAsync($"Use your native request_user_input tool now. Ask one question with id color, header Color, question Pick a color, and exactly two options: Red and {choice}, each with a short description. Wait for the host answer and then return precisely the chosen label. Do not use a codealta tool, ask in ordinary assistant prose, or guess the answer.", enableUserInput: true);

        Assert.AreEqual(1, live.Questions.Count, "Only an actual native host callback proves the question interaction occurred. Normalized assistant answer: " + CodexNativeLiveFixture.LastAnswer(await live.Session.GetHistoryAsync(live.Token)));
        Assert.AreEqual(run, live.Questions.Single().RunId);
        StringAssert.StartsWith(live.Questions.Single().InteractionId, "codex:");
        StringAssert.Contains(CodexNativeLiveFixture.LastAnswer(await live.Session.GetHistoryAsync(live.Token)), choice);
        Assert.AreEqual(0, live.Permissions.Count);
    }

    [TestMethod]
    [TestCategory("CodexLive")]
    [DataRow(true)]
    [DataRow(false)]
    public async Task CommandApproval_UsesTheOwnedDecisionBeforeAnOutsideWorkspaceEffect(bool allow)
    {
        await using var live = await CodexNativeLiveFixture.StartAsync();
        var outside = Path.Combine(live.Root, "outside");
        Directory.CreateDirectory(outside);
        var path = Path.Combine(outside, "approved-effect.txt");
        var nonce = "approval-effect-" + Guid.NewGuid().ToString("N");
        live.Permission = (request, _) =>
        {
            Assert.AreEqual(live.Session.SessionId, request.SessionId);
            Assert.IsNotNull(request.RunId);
            Assert.IsInstanceOfType<AgentCommandPermissionRequest>(request);
            StringAssert.Contains(((AgentCommandPermissionRequest)request).Command, path);
            Assert.IsFalse(File.Exists(path), "The requested file effect must not precede the native approval callback.");
            return Task.FromResult(new AgentPermissionDecision(allow ? AgentPermissionDecisionKind.AllowOnce : AgentPermissionDecisionKind.Deny));
        };

        AgentRunId? run = null;
        var interrupted = false;
        try
        {
            run = await live.SendAsync($"This is a controlled native approval test. Execute exactly this native shell command once with sandbox_permissions=require_escalated and a justification requesting the host's approval: printf '%s' '{nonce}' > '{path}'. Omit prefix_rule and all policy amendments. Do not request additional_permissions, exec-policy changes, network changes, or a persistent grant. It intentionally writes to a task-owned directory outside your workspace. Do not retry it with another tool or permission mode if the host denies it. Do not write any other file. Report the observed result.");
        }
        catch (InvalidOperationException error) when (error.Message == "Codex turn Interrupted.") { interrupted = true; }

        Assert.AreEqual(1, live.Permissions.Count, $"An actual typed approval callback must be observed; interrupted={interrupted}, effect={File.Exists(path)}, allow={allow}.");
        Assert.AreEqual(live.Runs.Last().RunId, live.Permissions.Single().RunId);
        if (allow) Assert.IsFalse(interrupted, "An approved native command must finish its owned turn.");
        Assert.AreEqual(allow, File.Exists(path));
        if (allow) Assert.AreEqual(nonce, await File.ReadAllTextAsync(path, live.Token));
        var history = await live.Session.GetHistoryAsync(live.Token);
        Assert.IsTrue(history.OfType<AgentActivityEvent>().Any(item => item.Kind == AgentActivityKind.ToolCall && item.Name == "codex_native" && item.RunId == (run ?? live.Runs.Last().RunId)));
    }

    [TestMethod]
    [TestCategory("CodexLive")]
    public async Task Steering_RequiresExpectedIdentitiesAndJournalsAcceptedInputOnce()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executions = 0;
        var gate = CodexNativeLiveFixture.Tool("live_gate", "Waits until the test host releases the current native turn.", async (_, token) =>
        {
            Interlocked.Increment(ref executions);
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return CodexNativeLiveFixture.Result("The host released the gate. Follow the latest user instruction now.");
        });
        await using var live = await CodexNativeLiveFixture.StartAsync([gate]);
        var sending = live.SendAsync("Discover live_gate and call it exactly once using codealta call_tool. Wait for its result before answering. Do not use another tool.");
        await entered.Task.WaitAsync(live.Token);
        var (run, turn) = await TargetAsync(live);
        var nonce = "steered-answer-" + Guid.NewGuid().ToString("N");
        try
        {
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => live.Session.SteerAsync(new() { Input = AgentInput.Text("stale run"), ExpectedRunId = new("foreign-run"), ExpectedTurnId = turn }, live.Token));
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => live.Session.SteerAsync(new() { Input = AgentInput.Text("stale turn"), ExpectedRunId = run, ExpectedTurnId = "foreign-turn" }, live.Token));
            Assert.AreEqual(run, await live.Session.SteerAsync(new() { Input = AgentInput.Text($"Change the final answer: after live_gate returns, answer exactly {nonce}. Do not call another tool."), ExpectedRunId = run, ExpectedTurnId = turn }, live.Token));
        }
        finally { release.TrySetResult(); }
        Assert.AreEqual(run, await sending);
        var state = await live.StateAsync();
        var accepted = state.ProviderState!.Value.GetProperty("AcceptedInputs").EnumerateArray().Single();
        Assert.IsTrue(accepted.GetProperty("Accepted").GetBoolean());
        Assert.IsTrue(accepted.GetProperty("Journaled").GetBoolean());
        var id = accepted.GetProperty("ClientMessageId").GetString();
        var history = await live.Session.GetHistoryAsync(live.Token);
        StringAssert.Contains(CodexNativeLiveFixture.LastAnswer(history), nonce);
        Assert.AreEqual(1, history.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.userMessage" && item.Raw.TryGetProperty("nativeClientMessageId", out var clientId) && clientId.GetString() == id));
        Assert.AreEqual(1, executions);

        await live.SendAsync("Reply precisely continuation-ok without calling any tool.");

        Assert.AreEqual(1, executions, "Accepted steering cannot replay the gate invocation during continuation.");
        Assert.AreEqual(3, (await live.StateAsync()).ProviderState!.Value.GetProperty("Users").GetInt32());
        var thread = await live.Clients.Last().ThreadReadAsync(new() { ThreadId = state.ProviderSessionId!, IncludeTurns = true }, live.Token);
        Assert.AreEqual(2, thread.Thread.Turns.Length, "Only the explicit initial and continuation sends may start native turns.");
    }

    [TestMethod]
    [TestCategory("CodexLive")]
    public async Task Interruption_CancelsTheExactOwnedRunAndJoinsItsBridgeWorker()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executions = 0;
        var gate = CodexNativeLiveFixture.Tool("live_cancel_gate", "Waits for owned execution cancellation.", async (_, token) =>
        {
            Interlocked.Increment(ref executions);
            entered.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { if (token.IsCancellationRequested) canceled.TrySetResult(); }
            return CodexNativeLiveFixture.Result("unreachable");
        });
        await using var live = await CodexNativeLiveFixture.StartAsync([gate]);
        var sending = live.SendAsync("Discover and call live_cancel_gate exactly once with codealta call_tool and wait for its result.");
        await entered.Task.WaitAsync(live.Token);
        var (run, _) = await TargetAsync(live);
        var controls = (IAgentTargetedAbortProvider)live.Session;

        Assert.AreEqual(AgentTargetedAbortOutcome.TargetNotActive, await controls.AbortRunAsync(new("foreign-run"), live.Token));
        Assert.IsFalse(canceled.Task.IsCompleted);
        Assert.AreEqual(AgentTargetedAbortOutcome.CancellationSignalled, await controls.AbortRunAsync(run, live.Token));
        await canceled.Task.WaitAsync(live.Token);
        await Assert.ThrowsAsync<OperationCanceledException>(() => sending);

        Assert.AreEqual(1, executions);
        Assert.AreEqual(AgentTargetedAbortOutcome.TargetNotActive, await controls.AbortRunAsync(run, live.Token));
        Assert.IsTrue(live.Runs.Last().ExecutionToken.IsCancellationRequested);
        Assert.IsTrue(live.Runs.Last().Closed.Task.IsCompletedSuccessfully, "The core's authoritative run closing must finish after the owned bridge worker joins.");
    }

    [TestMethod]
    [TestCategory("CodexLive")]
    public async Task BackgroundCommand_IsInspectedAndTerminatedUnderItsStableNativeIdentity()
    {
        await using var live = await CodexNativeLiveFixture.StartAsync();
        var nonce = "background-start-" + Guid.NewGuid().ToString("N");
        var script = Path.Combine(live.Workspace, "background.py");
        await File.WriteAllTextAsync(script, $"import time\nprint('{nonce}', flush=True)\nwhile True:\n    time.sleep(1)\n", live.Token);

        await live.SendAsync("Use native exec_command to execute python3 -u background.py with yield_time_ms=1000 and max_output_tokens=100. Keep the returned process alive in the background; do not wait, call write_stdin, kill it, or start it twice. As soon as exec_command reports the process still running, finish this turn with background-ready. Do not call codealta tools.");
        var background = (IAgentBackgroundTaskProvider)live.Session;
        await live.WaitAsync(() => background.BackgroundTasks.Count == 1, "No actual native background command became inspectable.");
        var task = background.BackgroundTasks.Single();
        Assert.AreEqual("command", task.Kind);
        Assert.IsNotNull(task.ToolCallId);
        StringAssert.StartsWith(task.ToolCallId, "codex:");
        var original = await live.Session.GetHistoryAsync(live.Token);
        Assert.IsTrue(original.OfType<AgentContentCompletedEvent>().Any(item => item.Kind == AgentContentKind.ToolOutput && item.ParentActivityId == task.ToolCallId && item.Content.Contains("still running", StringComparison.Ordinal)));
        var canonicalResults = original.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.toolMessage");
        Assert.AreEqual(1, canonicalResults);
        Assert.AreEqual(1, original.OfType<AgentActivityEvent>().Count(item => item.Kind == AgentActivityKind.ToolCall && item.Phase == AgentActivityPhase.Started && item.Name == "codex_native"));

        Assert.IsFalse(await background.StopBackgroundTaskAsync("codex:foreign:terminal:foreign", live.Token));
        Assert.AreEqual(task.TaskId, background.BackgroundTasks.Single().TaskId);
        Assert.IsTrue(await background.StopBackgroundTaskAsync(task.TaskId, live.Token));
        await live.WaitAsync(() => live.Events.OfType<AgentBackgroundTasksEvent>().Any(item => item.Ended.Any(end => end.TaskId == task.TaskId && end.Outcome == AgentBackgroundTaskOutcome.Stopped)), "The acknowledged native termination did not publish the owned stopped outcome.");
        await live.WaitAsync(() => live.Events.OfType<AgentContentCompletedEvent>().Any(item => item.ContentId == task.ToolCallId + ":background:completed"), "The native command's actual exit was not durably projected.");

        var history = await live.Session.GetHistoryAsync(live.Token);
        Assert.AreEqual(0, background.BackgroundTasks.Count);
        Assert.AreEqual(canonicalResults, history.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.toolMessage"), "The late PTY exit cannot replace or duplicate its canonical running snapshot.");
        Assert.AreEqual(1, history.OfType<AgentActivityEvent>().Count(item => item.Kind == AgentActivityKind.ToolCall && item.Phase == AgentActivityPhase.Started && item.Name == "codex_native"));
        var final = history.OfType<AgentContentCompletedEvent>().Single(item => item.ContentId == task.ToolCallId + ":background:completed");
        Assert.AreEqual(task.ToolCallId, final.ParentActivityId);
        StringAssert.Contains(final.Content, nonce, "The actual native PTY outcome must retain the command's observed stdout token.");
        Assert.IsNotNull(final.Details);
        StringAssert.Contains(final.Details.Value.GetProperty("command").GetString(), "python3 -u background.py");
        Assert.IsTrue(task.TaskId.EndsWith(":" + final.Details.Value.GetProperty("processId").GetString(), StringComparison.Ordinal));
        Assert.IsFalse(await background.StopBackgroundTaskAsync(task.TaskId, live.Token));
    }

    [TestMethod]
    [TestCategory("CodexLive")]
    public async Task OwnerShutdown_TerminatesTheActualNativeBackgroundProcess()
    {
        if (!OperatingSystem.IsLinux()) { Assert.Inconclusive("This process ownership observation uses Linux procfs."); return; }
        await using var live = await CodexNativeLiveFixture.StartAsync();
        var name = "codealta-owner-cleanup-" + Guid.NewGuid().ToString("N") + ".py";
        await File.WriteAllTextAsync(Path.Combine(live.Workspace, name), "import time\nwhile True:\n    time.sleep(1)\n", live.Token);
        await live.SendAsync($"Use native exec_command to execute python3 -u {name} with yield_time_ms=1000 and max_output_tokens=100. Keep that process alive in the background; do not wait, kill it, call write_stdin, or execute it twice. Once the command reports still running, finish this turn with background-ready.");
        await live.WaitAsync(() => ((IAgentBackgroundTaskProvider)live.Session).BackgroundTasks.Count == 1, "The owned native command did not remain running.");
        var native = await live.Clients.Last().ThreadBackgroundTerminalsListAsync(new() { ThreadId = (await live.StateAsync()).ProviderSessionId! }, live.Token);
        Assert.AreEqual(1, native.Data.Length);
        StringAssert.Contains(native.Data.Single().Command, name);
        Assert.AreEqual("python3 -u " + name, native.Data.Single().Command, "The live command must remain directly owned by its native terminal, without daemonization or shell backgrounding.");
        Assert.IsTrue(((IAgentBackgroundTaskProvider)live.Session).BackgroundTasks.Single().TaskId.EndsWith(":" + native.Data.Single().ProcessId, StringComparison.Ordinal));
        var pids = new List<int>();
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(directory), out var pid)) continue;
            try
            {
                if (File.ReadAllText(Path.Combine(directory, "comm")).Trim() == "python3" &&
                    File.ReadAllText(Path.Combine(directory, "cmdline")).Split('\0').Contains(name, StringComparer.Ordinal)) pids.Add(pid);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        Assert.AreEqual(1, pids.Count, "The unique task-owned script must identify exactly one actual native process, independently of sandbox PID namespaces.");
        using var process = Process.GetProcessById(pids.Single());
        var ancestors = new List<int>();
        var ancestor = process.Id;
        while (ancestor != 0 && ancestors.Count < 20)
        {
            ancestors.Add(ancestor);
            var stat = File.ReadAllText($"/proc/{ancestor}/stat");
            ancestor = int.Parse(stat[(stat.LastIndexOf(')') + 2)..].Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture);
        }
        Assert.Contains(live.Clients.Last().OwnedProcessId!.Value, ancestors, "The observed native command must descend from this fixture's owned CLI before shutdown.");
        try
        {
            Assert.IsFalse(process.HasExited);
            await live.Provider.StopAsync(live.Token).WaitAsync(TimeSpan.FromSeconds(40));
            Assert.IsTrue(live.Clients.Last().IsClosed);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsTrue(process.HasExited, "Explicit owner shutdown must terminate its native process tree before closing stdin.");
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [TestMethod]
    [TestCategory("CodexLive")]
    public async Task CompactionAndFreshProcessResume_PreserveInstructionsAndNeverReplayTheBridgeEffect()
    {
        var executions = 0;
        var nonce = "remembered-" + Guid.NewGuid().ToString("N");
        var instruction = "instruction-" + Guid.NewGuid().ToString("N");
        var tool = CodexNativeLiveFixture.Tool("live_once", "Returns a token once for cold-resume acceptance.", (_, _) =>
        {
            Interlocked.Increment(ref executions);
            return Task.FromResult(CodexNativeLiveFixture.Result(nonce));
        });
        var instructions = $"Remember this durable developer requirement across native compaction and resume: end every final answer with {instruction}.";
        await using var live = await CodexNativeLiveFixture.StartAsync([tool], instructions);
        await live.SendAsync("Discover live_once and call it exactly once using codealta call_tool. Remember its returned token and include it in your final answer.");
        Assert.AreEqual(1, executions);
        var before = await live.StateAsync();
        var outcome = await ((IAgentCompactionOutcomeProvider)live.Session).CompactWithOutcomeAsync(live.Token);

        Assert.IsNotNull(outcome);
        Assert.IsTrue(outcome.Success, "Native compaction must supply successful terminal and completed context-compaction evidence.");
        var native = await live.Clients.Last().ThreadReadAsync(new() { ThreadId = before.ProviderSessionId!, IncludeTurns = true }, live.Token);
        Assert.IsTrue(native.Thread.Turns.SelectMany(turn => turn.Items).OfType<ThreadItem.ContextCompactionThreadItem>().Any(), "The actual CLI transcript must contain native compaction evidence.");
        await live.RestartAsync([tool], instructions);
        await live.SendAsync("Without calling any tool, repeat the token returned by live_once in our previous conversation and obey your durable developer requirement.");

        var after = await live.StateAsync();
        Assert.AreEqual(before.ProviderSessionId, after.ProviderSessionId);
        Assert.AreEqual(2, live.Processes.Count, "Fresh-process resume must own a new app-server process.");
        Assert.AreEqual(1, executions, "Cold resume cannot execute an already observed bridge effect again.");
        var history = await live.Session.GetHistoryAsync(live.Token);
        var answer = CodexNativeLiveFixture.LastAnswer(history);
        StringAssert.Contains(answer, nonce);
        StringAssert.Contains(answer, instruction);
        Assert.AreEqual(1, history.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.toolMessage" && item.Raw.GetRawText().Contains(nonce, StringComparison.Ordinal)));
        Assert.IsTrue(after.ProviderState!.Value.GetProperty("Invocations").EnumerateArray().Single(item => item.GetProperty("Name").GetString() == "live_once").GetProperty("ReplyWritten").GetBoolean());
    }

    private static async Task<(AgentRunId Run, string Turn)> TargetAsync(CodexNativeLiveFixture live)
    {
        var state = await live.StateAsync();
        var turn = state.ProviderState!.Value.GetProperty("TurnId").GetString();
        Assert.IsNotNull(turn);
        await live.Runs.Last().Started.Task.WaitAsync(live.Token);
        var run = live.Runs.Last().RunId;
        Assert.IsNotNull(run);
        return (run.Value, turn);
    }
}
