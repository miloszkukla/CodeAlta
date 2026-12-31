using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Agent.Runtime;

namespace CodeAlta.Agent.Codex.Tests;

[TestClass]
public sealed class CodexNativeChildLifetimeTests
{
    [TestMethod]
    public async Task RetainedChildCommand_PublishesLateOutputAndOutcomeToItsOriginalSubscriberAfterJournalCommit()
    {
        const string callId = "codex:child-a:child-turn:retained-command";
        var outputAppending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOutput = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finalAppending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFinal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new CodexNativeChildFixture();
        await fixture.StartAsync(beforeAppend: async events =>
        {
            if (events.OfType<AgentContentDeltaEvent>().Any(item => item.ContentId == callId + ":background:output"))
            {
                outputAppending.TrySetResult();
                await releaseOutput.Task;
            }
            if (events.OfType<AgentContentCompletedEvent>().Any(item => item.ContentId == callId + ":background:completed"))
            {
                finalAppending.TrySetResult();
                await releaseFinal.Task;
            }
        });
        await fixture.AttachAsync("child-a", "thread-1", "turn-1", "child-turn");
        var view = fixture.Views["child-a"];
        var published = new ConcurrentQueue<AgentEvent>();
        var outputPublished = new TaskCompletionSource<AgentContentDeltaEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finalPublished = new TaskCompletionSource<AgentContentCompletedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = view.Subscribe(item =>
        {
            published.Enqueue(item);
            if (item is AgentContentDeltaEvent delta && delta.ContentId == callId + ":background:output") outputPublished.TrySetResult(delta);
            if (item is AgentContentCompletedEvent completed && completed.ContentId == callId + ":background:completed") finalPublished.TrySetResult(completed);
        });
        var command = ScriptedCodexServer.Command("retained-command", "inProgress");
        command["processId"] = "child-process";
        fixture.Server.BackgroundTerminals.Add(ScriptedCodexServer.Background("child-process", "retained-command"));
        await fixture.Server.ItemAsync("item/started", "child-turn", command, "child-a");
        await fixture.FinishChildAsync("child-a", "child-turn", "child command continues in background");
        var originalHistory = await fixture.WaitForHistoryAsync(view, history => history.OfType<AgentActivityEvent>().Any(item => item.Kind == AgentActivityKind.Turn && item.Phase == AgentActivityPhase.Completed && item.RunId?.Value == "codex:child-a:child-turn"));
        var originalResult = originalHistory.OfType<AgentRawEvent>().Single(item => item.BackendEventType == "local.toolMessage").Raw;
        var running = originalResult.Deserialize(AgentJsonSerializerContext.Default.AgentConversationMessage)!.Parts.OfType<AgentMessagePart.ToolResult>().Single();
        Assert.AreEqual(callId, running.CallId);
        Assert.IsTrue(running.Result.Success);
        Assert.AreEqual(AgentToolResultOrigin.Observed, running.Result.Origin);
        StringAssert.Contains(running.Result.Items.OfType<AgentToolResultItem.Text>().Single().Value, "running");
        await fixture.FinishRootAsync();
        await fixture.Core.Session.DisposeAsync();

        try
        {
            await fixture.Server.NotifyAsync("item/commandExecution/outputDelta", new JsonObject { ["threadId"] = "child-a", ["turnId"] = "child-turn", ["itemId"] = "retained-command", ["delta"] = "late child output" });
            await outputAppending.Task.WithinAsync(TestTime.Seconds(5));
            Assert.IsFalse(outputPublished.Task.IsCompleted, "The original child subscription must wait for the late-output journal commit.");
            Assert.AreEqual(0, (await fixture.Core.Store.ReadEventsAsync(view.SessionId)).OfType<AgentContentDeltaEvent>().Count(item => item.ContentId == callId + ":background:output"));
            await fixture.Server.Client.AccountReadAsync(new());
            releaseOutput.TrySetResult();
            var output = await outputPublished.Task.WithinAsync(TestTime.Seconds(5));
            Assert.AreEqual(view.SessionId, output.SessionId);
            Assert.AreEqual(AgentContentKind.CommandOutput, output.Kind);
            Assert.AreEqual("codex:child-a:child-turn", output.RunId?.Value);
            Assert.AreEqual(callId, output.ParentActivityId);
            Assert.AreEqual("late child output", output.Delta);
            Assert.AreEqual(1, (await fixture.Core.Store.ReadEventsAsync(view.SessionId)).OfType<AgentContentDeltaEvent>().Count(item => item == output));

            var final = ScriptedCodexServer.Command("retained-command", "failed", "observed child exit");
            final["processId"] = "child-process";
            final["exitCode"] = 7;
            await fixture.Server.ItemAsync("item/completed", "child-turn", final, "child-a");
            await finalAppending.Task.WithinAsync(TestTime.Seconds(5));
            Assert.IsFalse(finalPublished.Task.IsCompleted, "The original child subscription must wait for the final native-outcome journal commit.");
            Assert.AreEqual(0, (await fixture.Core.Store.ReadEventsAsync(view.SessionId)).OfType<AgentContentCompletedEvent>().Count(item => item.ContentId == callId + ":background:completed"));
            await fixture.Server.Client.AccountReadAsync(new());
            releaseFinal.TrySetResult();
            var completed = await finalPublished.Task.WithinAsync(TestTime.Seconds(5));
            Assert.AreEqual(view.SessionId, completed.SessionId);
            Assert.AreEqual(AgentContentKind.ToolOutput, completed.Kind);
            Assert.AreEqual("codex:child-a:child-turn", completed.RunId?.Value);
            Assert.AreEqual(callId, completed.ParentActivityId);
            Assert.AreEqual("observed child exit", completed.Content);
            Assert.IsNotNull(completed.Details);
            Assert.AreEqual("failed", completed.Details.Value.GetProperty("status").GetString());
            Assert.AreEqual(7, completed.Details.Value.GetProperty("exitCode").GetInt32());
            fixture.Server.BackgroundTerminals.Clear();

            var history = await view.GetHistoryAsync();
            var stored = history.OfType<AgentContentCompletedEvent>().Single(item => item.ContentId == callId + ":background:completed");
            Assert.AreEqual(completed.SessionId, stored.SessionId);
            Assert.AreEqual(completed.RunId, stored.RunId);
            Assert.AreEqual(completed.ParentActivityId, stored.ParentActivityId);
            Assert.AreEqual(completed.Timestamp, stored.Timestamp);
            Assert.AreEqual(completed.Content, stored.Content);
            Assert.IsNotNull(stored.Details);
            Assert.IsTrue(JsonElement.DeepEquals(completed.Details.Value, stored.Details.Value));
            Assert.AreEqual(1, published.OfType<AgentContentDeltaEvent>().Count(item => item.ContentId == callId + ":background:output"));
            Assert.AreEqual(1, published.OfType<AgentContentCompletedEvent>().Count(item => item.ContentId == callId + ":background:completed"));
            var canonical = history.OfType<AgentRawEvent>().Single(item => item.BackendEventType == "local.toolMessage").Raw;
            Assert.IsTrue(JsonElement.DeepEquals(originalResult, canonical), "Late completion must preserve the original canonical running snapshot.");
            Assert.AreEqual(1, history.OfType<AgentActivityEvent>().Count(item => item.Kind == AgentActivityKind.ToolCall && item.Phase == AgentActivityPhase.Started && item.ActivityId == callId));
            Assert.AreEqual(0, fixture.Executions.Count);
            Assert.AreEqual(0, fixture.RootExecutions);
            Assert.AreEqual(0, fixture.Server.Requests("turn/inject_items").Length);
            fixture.AssertPassiveViews();
        }
        finally { releaseOutput.TrySetResult(); releaseFinal.TrySetResult(); }
    }

    [TestMethod]
    public async Task PendingChildApproval_DoesNotBlockSiblingsOrRootRetirementAndKeepsItsOriginalOwner()
    {
        await using var fixture = new CodexNativeChildFixture();
        var prompting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Permission = async (_, token) => { prompting.TrySetResult(); await release.Task.WaitAsync(token); return new(AgentPermissionDecisionKind.Deny); };
        await fixture.StartAsync();
        await fixture.AttachAsync("child-a", "thread-1", "turn-1", "child-turn-a");
        await fixture.AttachAsync("child-b", "thread-1", "turn-1", "child-turn-b");
        var original = fixture.Server;
        var approval = original.RequestHostAsync("blocked-child-approval", "item/commandExecution/requestApproval", new JsonObject
        {
            ["threadId"] = "child-a", ["turnId"] = "child-turn-a", ["itemId"] = "approval", ["startedAtMs"] = 100L, ["command"] = "child command", ["cwd"] = fixture.ChildPath("child-a"),
        });
        try
        {
            await prompting.Task.WithinAsync(TestTime.Seconds(5));
            var sibling = await original.ToolAsync("sibling-effect", "effect", "child-turn-b", "call_tool", CodexBridgeTests.Call("identify"), "child-b").WithinAsync(TestTime.Seconds(1));
            Assert.AreEqual("child:child-b", CodexBridgeTests.Output(sibling));
            Assert.IsFalse(approval.IsCompleted);
            await fixture.FinishRootAsync().WithinAsync(TestTime.Seconds(1));
            await fixture.Core.Session.DisposeAsync().AsTask().WithinAsync(TestTime.Seconds(1));
            await original.Client.AccountReadAsync(new());
            Assert.IsFalse(approval.IsCompleted);
            var child = await original.ToolAsync("retained-child-effect", "effect", "child-turn-a", "call_tool", CodexBridgeTests.Call("identify"), "child-a");
            Assert.AreEqual("child:child-a", CodexBridgeTests.Output(child));
        }
        finally { release.TrySetResult(); }
        Assert.AreEqual("decline", (await approval).GetProperty("result").GetProperty("decision").GetString());
        await fixture.FinishChildAsync("child-a", "child-turn-a", "retained child answer");
        await fixture.FinishChildAsync("child-b", "child-turn-b", "sibling child answer");

        Assert.AreEqual(fixture.Views["child-a"].SessionId, fixture.Permissions.Single().SessionId);
        Assert.AreEqual(1, fixture.Executions["child-a"]);
        Assert.AreEqual(1, fixture.Executions["child-b"]);
        Assert.AreEqual(0, fixture.RootPermissions);
        Assert.AreEqual(0, fixture.RootExecutions);
        var rootHistory = await fixture.Core.Store.ReadEventsAsync("session");
        Assert.AreEqual(1, rootHistory.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.userMessage"));
        Assert.AreEqual(1, rootHistory.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.toolMessage"));
        fixture.AssertPassiveViews();
    }

    [TestMethod]
    public async Task OrdinaryCodeAltaDelegate_RemainsEditableAndOwnsASeparateNativeProcess()
    {
        await using var fixture = new CodexNativeChildFixture();
        await fixture.StartAsync();
        await fixture.AttachAsync("native-child", "thread-1", "turn-1", "native-child-turn");
        var original = fixture.Server;
        fixture.Core.Factory.Configure = null;
        await using var runtime = new AgentRuntime(new("codex-server"), "Codex App Server", new() { StateRootPath = fixture.Core.Path,
            Providers = [new() { Provider = fixture.Core.Context.Provider, TurnExecutor = fixture.Core.Executor }] });
        await using var delegated = await runtime.CreateSessionAsync(new()
        {
            SessionId = "ordinary-delegate", ParentSessionId = fixture.Core.Session.SessionId, ProviderKey = "codex-server", Model = "test-model", WorkingDirectory = fixture.Core.Path,
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.Deny)),
        });

        await delegated.SendAsync(new() { Input = AgentInput.Text("first editable delegate input") });
        await delegated.SendAsync(new() { Input = AgentInput.Text("second editable delegate input") });
        await fixture.FinishChildAsync("native-child", "native-child-turn", "native child answer", original);
        await fixture.FinishRootAsync(original);

        var summary = (await fixture.Core.Store.GetSessionSummaryAsync(delegated.SessionId))!;
        Assert.IsNull(summary.NativeBinding);
        Assert.AreEqual(fixture.Core.Session.SessionId, summary.ParentSessionId);
        Assert.IsFalse(delegated is IAgentNativeSessionView);
        var history = await delegated.GetHistoryAsync();
        Assert.AreEqual(2, history.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.userMessage"));
        Assert.AreEqual(2, history.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.assistantMessage"));
        var root = (await fixture.Core.Store.GetStateAsync("session"))!.ProviderState!.Value.GetProperty("OwnerId").GetString();
        var separate = (await fixture.Core.Store.GetStateAsync(delegated.SessionId))!.ProviderState!.Value.GetProperty("OwnerId").GetString();
        Assert.AreNotEqual(root, separate);
        Assert.AreEqual(2, fixture.Core.Factory.Connections.Count);
        Assert.AreEqual(1, fixture.Core.Factory.Connections[0].Requests("thread/start").Length);
        Assert.AreEqual(1, fixture.Core.Factory.Connections[0].Requests("turn/start").Length);
        Assert.AreEqual(1, fixture.Core.Factory.Connections[1].Requests("thread/start").Length);
        Assert.AreEqual(2, fixture.Core.Factory.Connections[1].Requests("turn/start").Length);
        var launches = fixture.Core.Factory.ProcessOptions.ToArray();
        Assert.IsTrue(launches[0].EnableMultiAgentV2);
        Assert.IsFalse(launches[1].EnableMultiAgentV2);
        Assert.IsTrue(launches[1].DisableAgents, "An ordinary delegate without a child host must not start native subagents.");
        Assert.AreEqual(0, fixture.Executions.Count);
        Assert.AreEqual(0, fixture.RootExecutions);
    }

    [TestMethod]
    public async Task UnjoinedChildHostSetup_RetainsTheOwnerUntilItsCallbackActuallyJoins()
    {
        await using var fixture = new CodexNativeChildFixture();
        var preparing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.BeforePrepare = async (_, _) => { preparing.TrySetResult(); await release.Task; };
        await fixture.StartAsync(controlTimeout: TestTime.Milliseconds(250));
        await fixture.AnnounceAsync("child-a", "thread-1", "child-turn");
        await fixture.Server.ProveChildAsync("thread-1", "turn-1", "child-a");
        await preparing.Task.WithinAsync(TestTime.Seconds(5));
        await fixture.FinishRootAsync();
        AgentDependencyRetentionException retained;
        try { retained = await Assert.ThrowsAsync<AgentDependencyRetentionException>(() => fixture.Core.Executor.DisposeAsync().AsTask().WithinAsync(TestTime.Seconds(3))); }
        finally { release.TrySetResult(); }

        Assert.IsTrue(AgentDependencyRetentionException.Contains(retained));
        Assert.IsTrue(ExceptionGraph(retained).OfType<AgentDependencyRetentionException>().Any(error => error.Dependencies is CodexSession));
        await fixture.Core.Executor.DisposeAsync().AsTask().WithinAsync(TestTime.Seconds(3));
        await Assert.ThrowsAsync<IOException>(() => fixture.Server.Client.AccountReadAsync(new()));
        Assert.AreEqual(0, fixture.Views.Count);
        Assert.AreEqual(0, fixture.Executions.Count);
        Assert.AreEqual(1, fixture.Server.Requests("thread/start").Length);
        Assert.AreEqual(1, fixture.Server.Requests("turn/start").Length);
        Assert.AreEqual(0, fixture.Server.Requests("thread/resume").Length);
    }

    [TestMethod]
    [DataRow("failed", AgentActivityPhase.Failed)]
    [DataRow("interrupted", AgentActivityPhase.Canceled)]
    public async Task SettledNativeChildTerminal_RecordsItsOutcomeAndAcceptsALaterNativeTurnWithoutAnotherInterrupt(string status, AgentActivityPhase phase)
    {
        await using var fixture = new CodexNativeChildFixture();
        await fixture.StartAsync();
        await fixture.AttachAsync("child-a", "thread-1", "turn-1", "child-turn");
        var view = fixture.Views["child-a"];
        await fixture.WaitForHistoryAsync(view, items => items.OfType<AgentActivityEvent>().Any(item => item.RunId?.Value == "codex:child-a:child-turn" && item.Kind == AgentActivityKind.Turn && item.Phase == AgentActivityPhase.Started));

        await fixture.Server.CompleteAsync("child-turn", status, status == "failed" ? "observed native child failure" : null, "child-a");
        await fixture.WaitForHistoryAsync(view, items => items.OfType<AgentActivityEvent>().Any(item => item.RunId?.Value == "codex:child-a:child-turn" && item.Kind == AgentActivityKind.Turn && item.Phase == phase));
        Assert.AreEqual(AgentTargetedAbortOutcome.TargetNotActive, await ((IAgentTargetedAbortProvider)view).AbortRunAsync(new("codex:child-a:child-turn")));
        Assert.AreEqual(0, fixture.Server.Requests("turn/interrupt").Length);
        await fixture.Server.StartNativeTurnAsync("later-child-turn", "child-a");
        var reply = await fixture.Server.ToolAsync("later-child-call", "later-effect", "later-child-turn", "call_tool", CodexBridgeTests.Call("identify"), "child-a");
        await fixture.FinishChildAsync("child-a", "later-child-turn", "later native child answer");
        await fixture.FinishRootAsync();

        Assert.AreEqual("child:child-a", CodexBridgeTests.Output(reply));
        Assert.AreEqual(1, fixture.Executions["child-a"]);
        Assert.AreEqual(0, fixture.RootExecutions);
        Assert.AreEqual(0, fixture.Server.Requests("turn/interrupt").Length);
        fixture.AssertPassiveViews();
    }

    private static IEnumerable<Exception> ExceptionGraph(Exception error)
    {
        yield return error;
        var children = error is AggregateException aggregate ? aggregate.InnerExceptions : error.InnerException is { } inner ? [inner] : [];
        foreach (var child in children)
            foreach (var nested in ExceptionGraph(child)) yield return nested;
    }
}
