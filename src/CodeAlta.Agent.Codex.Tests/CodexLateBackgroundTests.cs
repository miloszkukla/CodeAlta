using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Agent.Runtime;

namespace CodeAlta.Agent.Codex.Tests;

[TestClass]
public sealed class CodexLateBackgroundTests
{
    [TestMethod]
    public async Task RetainedNativeCommand_CompletesTurnBeforeItsPtyExit()
    {
        await using var fixture = new CodexAcceptanceFixture();
        fixture.Factory.Configure = server => server.OnTurn = async (fake, _, turn) =>
        {
            var command = ScriptedCodexServer.Command("background-origin", "inProgress");
            command["processId"] = "retained-process";
            await fake.ItemAsync("item/started", turn, command);
            fake.BackgroundTerminals.Add(ScriptedCodexServer.Background("retained-process", "background-origin"));
            await fake.TextTurnAsync(turn, "the terminal remains running");
        };
        await fixture.CreateSessionAsync();

        await fixture.Session!.SendAsync(new() { Input = AgentInput.Text("start a retained native command") }).WaitAsync(TimeSpan.FromSeconds(2));

        var history = await fixture.Session.GetHistoryAsync();
        var result = history.OfType<AgentRawEvent>().Single(item => item.BackendEventType == "local.toolMessage").Raw
            .Deserialize(AgentJsonSerializerContext.Default.AgentConversationMessage)!.Parts.OfType<AgentMessagePart.ToolResult>().Single();
        Assert.AreEqual("codex:thread-1:turn-1:background-origin", result.CallId);
        Assert.IsTrue(result.Result.Success);
        Assert.AreEqual(AgentToolResultOrigin.Observed, result.Result.Origin);
        StringAssert.Contains(result.Result.Items.OfType<AgentToolResultItem.Text>().Single().Value, "running");
        Assert.AreEqual("codex:thread-1:terminal:retained-process", ((IAgentBackgroundTaskProvider)fixture.Session).BackgroundTasks.Single().TaskId);
        Assert.AreEqual(1, fixture.Server.Requests("turn/start").Length);
        Assert.AreEqual(1, fixture.Factory.Connections.Count);
    }

    [TestMethod]
    public async Task UnrelatedBackgroundTerminal_DoesNotExcuseMissingOrdinaryToolOutcome()
    {
        await using var fixture = new CodexAcceptanceFixture();
        fixture.Factory.Configure = server => server.OnTurn = async (fake, _, turn) =>
        {
            await fake.ItemAsync("item/started", turn, ScriptedCodexServer.Command("ordinary-command", "inProgress"));
            fake.BackgroundTerminals.Add(ScriptedCodexServer.Background("unrelated-process", "another-command"));
            await fake.TextTurnAsync(turn, "ordinary outcome is missing");
        };
        await fixture.CreateSessionAsync();

        try { await fixture.Session!.SendAsync(new() { Input = AgentInput.Text("run ordinary command") }).WaitAsync(TimeSpan.FromSeconds(2)); Assert.Fail("An unrelated terminal cannot supply the missing ordinary tool result."); }
        catch (IOException) { }
        catch (InvalidOperationException) { }

        var result = (await fixture.Session!.GetHistoryAsync()).OfType<AgentRawEvent>().Single(item => item.BackendEventType == "local.toolMessage").Raw
            .Deserialize(AgentJsonSerializerContext.Default.AgentConversationMessage)!.Parts.OfType<AgentMessagePart.ToolResult>().Single();
        Assert.IsFalse(result.Result.Success);
        Assert.AreEqual(AgentToolResultOrigin.SyntheticRecovery, result.Result.Origin);
        Assert.AreEqual(1, fixture.Server.Requests("turn/start").Length);
    }

    [TestMethod]
    [DataRow(false, "completed", 0)]
    [DataRow(true, "failed", 7)]
    public async Task LateBackgroundOutcome_PreservesOriginalIdentityJournalAndReplacementState(bool retireParent, string status, int exitCode)
    {
        var hostExecutions = 0;
        await using var fixture = new CodexAcceptanceFixture();
        fixture.Factory.Configure = server => server.OnTurn = async (fake, _, turn) =>
        {
            if (fake.ThreadId != "thread-1") { await fake.TextTurnAsync(turn, "replacement answer"); return; }
            var command = ScriptedCodexServer.Command("background-origin", "inProgress");
            command["processId"] = "retained-process";
            await fake.ItemAsync("item/started", turn, command);
            fake.BackgroundTerminals.Add(ScriptedCodexServer.Background("retained-process", "background-origin"));
            await fake.TextTurnAsync(turn, "the terminal remains running");
        };
        await fixture.CreateSessionAsync([CodexBridgeTests.Tool("codex_native", (_, _) => { hostExecutions++; return Task.FromResult(CodexBridgeTests.Result("must not execute")); })]);
        await fixture.Session!.SendAsync(new() { Input = AgentInput.Text("start retained process") }).WaitAsync(TimeSpan.FromSeconds(2));
        var original = fixture.Server;
        var sessionId = fixture.Session.SessionId;
        var callId = "codex:thread-1:turn-1:background-origin";
        IAgentSession? replacement = null;
        AgentSessionState? replacementState = null;
        if (retireParent)
        {
            await fixture.Session.DisposeAsync();
            var state = (await fixture.Store.GetStateAsync(sessionId))!;
            await fixture.Store.UpsertStateAsync(state with { ProviderSessionId = null, ProviderState = null });
            replacement = await fixture.Runtime.ResumeSessionAsync(sessionId, new()
            {
                WorkingDirectory = fixture.Path, OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
            });
            await replacement.SendAsync(new() { Input = AgentInput.Text("replacement prompt") }).WaitAsync(TimeSpan.FromSeconds(2));
            replacementState = await fixture.Store.GetStateAsync(sessionId);
        }

        try
        {
            await original.NotifyAsync("item/commandExecution/outputDelta", new JsonObject { ["threadId"] = "thread-1", ["turnId"] = "turn-1", ["itemId"] = "background-origin", ["delta"] = "late durable output" });
            await WaitForStoredAsync(fixture, item => item is AgentContentDeltaEvent { Kind: AgentContentKind.CommandOutput } delta && delta.ContentId == callId + ":background:output" && delta.Delta == "late durable output");
            var final = ScriptedCodexServer.Command("background-origin", status, "final observed output");
            final["processId"] = "retained-process";
            final["exitCode"] = exitCode;
            await original.ItemAsync("item/completed", "turn-1", final);
            original.BackgroundTerminals.Clear();
            var history = await WaitForStoredAsync(fixture, item => item is AgentContentCompletedEvent { Kind: AgentContentKind.ToolOutput } completed && completed.ContentId == callId + ":background:completed");

            var outcome = history.OfType<AgentContentCompletedEvent>().Single(item => item.ContentId == callId + ":background:completed");
            Assert.IsNotNull(outcome.Details);
            Assert.AreEqual("background-origin", outcome.Details.Value.GetProperty("id").GetString());
            Assert.AreEqual(status, outcome.Details.Value.GetProperty("status").GetString());
            Assert.AreEqual(exitCode, outcome.Details.Value.GetProperty("exitCode").GetInt32());
            Assert.AreEqual(1, history.OfType<AgentRawEvent>().Where(item => item.BackendEventType == "local.toolMessage").SelectMany(item => item.Raw.Deserialize(AgentJsonSerializerContext.Default.AgentConversationMessage)!.Parts.OfType<AgentMessagePart.ToolResult>()).Count(item => item.CallId == callId));
            Assert.AreEqual(0, hostExecutions);
            Assert.AreEqual(1, original.Requests("turn/start").Length);
            if (retireParent)
            {
                var state = (await fixture.Store.GetStateAsync(sessionId))!;
                Assert.AreEqual(replacementState!.ProviderSessionId, state.ProviderSessionId);
                Assert.IsTrue(JsonElement.DeepEquals(replacementState.ProviderState!.Value, state.ProviderState!.Value));
                Assert.AreEqual("thread-2", state.ProviderSessionId);
                Assert.AreEqual(1, fixture.Server.Requests("turn/start").Length);
            }
            else
            {
                var attached = await fixture.Session.GetHistoryAsync();
                Assert.AreEqual(1, attached.OfType<AgentContentDeltaEvent>().Count(item => item.ContentId == callId + ":background:output" && item.Delta == "late durable output"));
                Assert.AreEqual(1, attached.OfType<AgentContentCompletedEvent>().Count(item => item.ContentId == callId + ":background:completed"));
            }
        }
        finally { if (replacement is not null) await replacement.DisposeAsync(); }
    }

    [TestMethod]
    public async Task DisappearingTerminal_RetainsItsCommandUntilTheLateFailedOutcome()
    {
        await using var fixture = new CodexAcceptanceFixture();
        fixture.Factory.Configure = server => server.OnTurn = async (fake, _, turn) =>
        {
            var command = ScriptedCodexServer.Command("background-origin", "inProgress");
            command["processId"] = "retained-process";
            await fake.ItemAsync("item/started", turn, command);
            fake.BackgroundTerminals.Add(ScriptedCodexServer.Background("retained-process", "background-origin"));
            await fake.TextTurnAsync(turn, "the terminal remains running");
        };
        await fixture.CreateSessionAsync();
        await fixture.Session!.SendAsync(new() { Input = AgentInput.Text("start retained process") }).WaitAsync(TimeSpan.FromSeconds(2));
        var original = fixture.Server;
        var emptyPolls = 0;
        var observedEmpty = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        original.OnRequest = (_, frame) =>
        {
            if (frame.GetProperty("method").GetString() == "thread/backgroundTerminals/list" && original.BackgroundTerminals.Count == 0 && Interlocked.Increment(ref emptyPolls) >= 2) observedEmpty.TrySetResult();
            return Task.FromResult(false);
        };
        var ended = new TaskCompletionSource<AgentBackgroundTaskEnd>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = fixture.Session.Subscribe(item =>
        {
            if (item is AgentBackgroundTasksEvent update && update.Ended.SingleOrDefault(task => task.TaskId == "codex:thread-1:terminal:retained-process") is { } task) ended.TrySetResult(task);
        });
        original.BackgroundTerminals.Clear();

        await observedEmpty.Task.WaitAsync(TimeSpan.FromSeconds(4));

        Assert.IsFalse(ended.Task.IsCompleted, "List disappearance is not an observed command outcome.");
        Assert.AreEqual("codex:thread-1:terminal:retained-process", ((IAgentBackgroundTaskProvider)fixture.Session).BackgroundTasks.Single().TaskId);
        await original.Client.AccountReadAsync(new());
        var final = ScriptedCodexServer.Command("background-origin", "failed", "late failure output");
        final["processId"] = "retained-process";
        final["exitCode"] = 7;
        await original.ItemAsync("item/completed", "turn-1", final);
        var outcome = await ended.Task.WaitAsync(TimeSpan.FromSeconds(4));

        Assert.AreEqual(AgentBackgroundTaskOutcome.Failed, outcome.Outcome);
        var history = await WaitForStoredAsync(fixture, item => item is AgentContentCompletedEvent { ContentId: "codex:thread-1:turn-1:background-origin:background:completed" });
        Assert.AreEqual(7, history.OfType<AgentContentCompletedEvent>().Single(item => item.ContentId == "codex:thread-1:turn-1:background-origin:background:completed").Details!.Value.GetProperty("exitCode").GetInt32());
        Assert.AreEqual(1, history.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.toolMessage"));
        Assert.AreEqual(1, original.Requests("turn/start").Length);
    }

    [TestMethod]
    public async Task ProcessCommand_EmptyTerminalListWaitsForDelayedObservedExit()
    {
        var terminalSent = false;
        var emptyList = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new CodexAcceptanceFixture();
        fixture.Factory.Configure = server =>
        {
            server.OnRequest = (_, frame) =>
            {
                if (terminalSent && frame.GetProperty("method").GetString() == "thread/backgroundTerminals/list") emptyList.TrySetResult();
                return Task.FromResult(false);
            };
            server.OnTurn = async (fake, _, turn) =>
            {
                var command = ScriptedCodexServer.Command("short-command", "inProgress");
                command["processId"] = "short-process";
                await fake.ItemAsync("item/started", turn, command);
                await fake.TextTurnAsync(turn, "finishing terminal");
                terminalSent = true;
                await emptyList.Task;
                var final = ScriptedCodexServer.Command("short-command", "completed", "actual observed exit");
                final["processId"] = "short-process";
                await fake.ItemAsync("item/completed", turn, final);
            };
        };
        await fixture.CreateSessionAsync();

        await fixture.Session!.SendAsync(new() { Input = AgentInput.Text("short command") }).WaitAsync(TimeSpan.FromSeconds(2));

        var result = (await fixture.Session.GetHistoryAsync()).OfType<AgentRawEvent>().Single(item => item.BackendEventType == "local.toolMessage").Raw
            .Deserialize(AgentJsonSerializerContext.Default.AgentConversationMessage)!.Parts.OfType<AgentMessagePart.ToolResult>().Single().Result;
        Assert.IsTrue(result.Success);
        Assert.AreEqual(AgentToolResultOrigin.Observed, result.Origin);
        Assert.AreEqual("actual observed exit", result.Items.OfType<AgentToolResultItem.Text>().Single().Value);
        Assert.AreEqual(1, fixture.Server.Requests("turn/start").Length);
        Assert.AreEqual(0, ((IAgentBackgroundTaskProvider)fixture.Session).BackgroundTasks.Count);
    }

    private static async Task<IReadOnlyList<AgentEvent>> WaitForStoredAsync(CodexAcceptanceFixture fixture, Func<AgentEvent, bool> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var history = await fixture.Store.ReadEventsAsync(fixture.Session!.SessionId, deadline.Token);
            if (history.Any(condition)) return history;
            await Task.Delay(1, deadline.Token);
        }
    }
}
