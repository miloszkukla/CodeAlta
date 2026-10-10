using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Agent.Runtime;

namespace CodeAlta.Agent.Codex.Tests;

[TestClass]
public sealed class CodexPhase4ReviewTests
{
    [TestMethod]
    [DataRow("intent")]
    [DataRow("result")]
    [DataRow("checkpoint")]
    [DataRow("image")]
    [DataRow("reply")]
    public async Task ChildBridgeInfrastructureFailure_SettlesItsOwnedTurnWithoutRetryingHostEffects(string failure)
    {
        await using var fixture = new CodexNativeChildFixture();
        var boundary = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executions = 0;
        var callId = "codex:child-a:child-turn:effect";
        var injected = false;
        async Task FailAsync()
        {
            boundary.TrySetResult();
            await release.Task;
            injected = true;
            failed.TrySetResult();
            throw new IOException("Owned child " + failure + " persistence failed.");
        }
        fixture.ToolFactory = binding => [CodexBridgeTests.Tool("identify", async (invocation, token) =>
        {
            Assert.AreEqual(binding.SessionId, invocation.SessionId);
            if (binding.ThreadId != "child-a") return CodexBridgeTests.Result("sibling keeps progressing");
            Interlocked.Increment(ref executions);
            if (failure == "image")
            {
                boundary.TrySetResult();
                await release.Task.WaitAsync(token);
                failed.TrySetResult();
                return new(true, [new AgentToolResultItem.LocalImage(System.IO.Path.Combine(binding.WorkingDirectory, "missing-child-image.png"), "image/png")]);
            }
            if (failure == "reply") { boundary.TrySetResult(); await release.Task.WaitAsync(token); }
            return CodexBridgeTests.Result("observed child effect");
        })];
        await fixture.StartAsync(beforeAppend: async events =>
        {
            if (injected) return;
            if (failure == "intent" && events.OfType<AgentRawEvent>().Any(item => item.BackendEventType == "codex.childCheckpoint" && ContainsInvocation(item.Raw.GetProperty("Binding"), callId, observed: false)))
                await FailAsync();
            if (failure == "result" && events.OfType<AgentRawEvent>().Any(item => item.BackendEventType == "local.toolMessage" && ToolResults([item]).Any(result => result.CallId == callId)))
                await FailAsync();
        }, beforeState: async state =>
        {
            if (!injected && failure == "checkpoint" && state.SessionId != "session" && state.ProviderState is { } provider && ContainsInvocation(provider, callId, observed: true))
                await FailAsync();
        });
        await fixture.AttachAsync("child-a", "thread-1", "turn-1", "child-turn");
        await fixture.AttachAsync("child-b", "thread-1", "turn-1", "sibling-turn");
        var view = fixture.Views["child-a"];
        var writeFailed = failure == "reply" ? fixture.Server.FailHostReplyFor("failed-child-reply") : null;
        var waiting = fixture.Server.ToolAsync("failed-child-reply", "effect", "child-turn", "call_tool", CodexBridgeTests.Call("identify"), "child-a");
        Task<JsonElement>? duplicate = null;
        var nativeTerminalReleased = false;
        try
        {
            await boundary.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (failure != "reply") duplicate = fixture.Server.ToolAsync("duplicate-child-reply", "effect", "child-turn", "call_tool", CodexBridgeTests.Call("identify"), "child-a");
            var sibling = await fixture.Server.ToolAsync("sibling-reply", "effect", "sibling-turn", "call_tool", CodexBridgeTests.Call("identify"), "child-b");
            Assert.AreEqual("sibling keeps progressing", CodexBridgeTests.Output(sibling));
            Assert.IsFalse(waiting.IsCompleted);
            release.TrySetResult();
            await (writeFailed?.Task ?? failed.Task).WaitAsync(TimeSpan.FromSeconds(5));
            if (failure == "reply")
            {
                await Assert.ThrowsAsync<IOException>(() => fixture.Server.Client.AccountReadAsync(new()));
                await RequireAsync(() => fixture.RootSending.IsCompleted, "A failed shared reply write did not settle its owner.");
                await Assert.ThrowsAsync<Exception>(() => fixture.RootSending);
                Assert.AreEqual(1, ToolResults(await view.GetHistoryAsync()).Count(result => result.CallId == callId && result.Result.Origin == AgentToolResultOrigin.Observed));
            }
            else
            {
                await fixture.FinishRootAsync();
                await fixture.FinishChildAsync("child-b", "sibling-turn", "sibling final answer");
                await RequireAsync(() => fixture.Server.Requests("turn/interrupt").Any(frame => frame.GetProperty("params").GetProperty("threadId").GetString() == "child-a" &&
                    frame.GetProperty("params").GetProperty("turnId").GetString() == "child-turn"), "A child worker infrastructure failure did not interrupt its owned waiting native turn.");
                var interrupts = fixture.Server.Requests("turn/interrupt");
                Assert.IsTrue(interrupts.All(frame => frame.GetProperty("params").GetProperty("threadId").GetString() == "child-a"));
                await fixture.Server.CompleteAsync("child-turn", "interrupted", threadId: "child-a");
                nativeTerminalReleased = true;
                await fixture.WaitForHistoryAsync(view, history => history.OfType<AgentActivityEvent>().Any(item => item.Kind == AgentActivityKind.Turn &&
                    item.ActivityId == "codex:child-a:child-turn" && item.Phase is AgentActivityPhase.Failed or AgentActivityPhase.Canceled));
                await RequireAsync(() => !view.CanControl, "A failed child projector remained exposed as a controllable native view.");
                Assert.IsFalse((await duplicate!.WaitAsync(TimeSpan.FromSeconds(2))).GetProperty("result").GetProperty("success").GetBoolean());
                await fixture.Server.StartNativeTurnAsync("later-child-turn", "child-a");
                var denied = await fixture.Server.ToolAsync("later-child-reply", "effect", "later-child-turn", "call_tool", CodexBridgeTests.Call("identify"), "child-a").WaitAsync(TimeSpan.FromSeconds(2));
                Assert.IsFalse(denied.GetProperty("result").GetProperty("success").GetBoolean());
                await fixture.Server.Client.AccountReadAsync(new());
                await fixture.Server.CompleteAsync("later-child-turn", "interrupted", threadId: "child-a");
                Assert.AreEqual(1, (await fixture.Views["child-b"].GetHistoryAsync()).OfType<AgentContentCompletedEvent>().Count(item => item.Content == "sibling final answer"));
                Assert.AreEqual(1, (await fixture.Core.Store.ReadEventsAsync("session")).OfType<AgentContentCompletedEvent>().Count(item => item.Content == "root complete"));
            }
            Assert.AreEqual(failure == "intent" ? 0 : 1, executions);
            Assert.AreEqual(0, fixture.RootExecutions);
            Assert.IsFalse(fixture.Server.Frames.Any(frame => !frame.TryGetProperty("method", out _) && frame.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() == "failed-child-reply"));
            Assert.AreEqual(1, fixture.Server.Requests("turn/start").Length);
            Assert.AreEqual(0, fixture.Server.Requests("thread/inject_items").Length);
        }
        finally
        {
            release.TrySetResult();
            if (!nativeTerminalReleased && failure != "reply") await fixture.Server.CompleteAsync("child-turn", "interrupted", threadId: "child-a");
        }
    }

    [TestMethod]
    [DataRow("commandExecution")]
    [DataRow("fileChange")]
    [DataRow("mcpToolCall")]
    public async Task ActiveColdChild_WithAnEarlierCompletedNativeItem_ReusesItsObservedResult(string type)
    {
        await using var fixture = new CodexNativeChildFixture();
        await fixture.StartAsync();
        await fixture.AttachAsync("child-a", "thread-1", "turn-1", "original-turn");
        await fixture.FinishChildAsync("child-a", "original-turn", "original child answer");
        await fixture.FinishRootAsync();
        var binding = fixture.Views["child-a"].Binding;
        var description = fixture.Server.NativeThreads["child-a"].DeepClone().AsObject();
        await fixture.Core.Session.DisposeAsync();
        await fixture.Core.Executor.DisposeAsync();
        fixture.Views.Clear();
        fixture.Core.Factory.Configure = server =>
        {
            var completed = NativeItem(type, "earlier-item", "completed", "earlier observed native outcome");
            var unfinished = ScriptedCodexServer.Command("unfinished-item", "inProgress");
            var active = ScriptedCodexServer.Turn("active-turn", "inProgress", completed, unfinished);
            var native = description.DeepClone().AsObject();
            native["turns"] = new JsonArray(active.DeepClone());
            native["status"] = new JsonObject { ["type"] = "active", ["activeFlags"] = new JsonArray() };
            server.NativeThreads["child-a"] = native;
            server.ThreadTurns["child-a"] = [active];
            var pending = ScriptedCodexServer.ItemEntry("active-turn", unfinished);
            pending["completedAtMs"] = null;
            server.ThreadItems["child-a"] = [ScriptedCodexServer.ItemEntry("active-turn", completed), pending];
        };
        await using var executor = new CodexTurnExecutor(fixture.Core.Factory.CreateOptions(controlTimeout: TimeSpan.FromSeconds(5)));
        await using var runtime = new AgentRuntime(new("codex-server"), "Codex App Server", new() { StateRootPath = fixture.Core.Path,
            Providers = [new() { Provider = fixture.Core.Context.Provider, TurnExecutor = executor }] });
        var view = (IAgentNativeSessionView)await runtime.ResumeSessionAsync(binding.SessionId, new() { NativeChildren = fixture.Host, OnPermissionRequest = DenyAsync });
        var history = await fixture.WaitForHistoryAsync(view, items => items.OfType<AgentActivityEvent>().Any(item => item.Kind == AgentActivityKind.ToolCall && item.Phase == AgentActivityPhase.Started && item.ActivityId == "codex:child-a:active-turn:unfinished-item"));
        var observed = ToolResults(history).Single(result => result.CallId == "codex:child-a:active-turn:earlier-item");
        Assert.AreEqual(AgentToolResultOrigin.Observed, observed.Result.Origin);
        Assert.IsTrue(observed.Result.Success);
        StringAssert.Contains(string.Join("\n", observed.Result.Items.OfType<AgentToolResultItem.Text>().Select(item => item.Value)), "earlier observed native outcome");

        await fixture.Server.ItemAsync("item/completed", "active-turn", ScriptedCodexServer.Command("unfinished-item", "completed", "later observed native outcome"), "child-a");
        await fixture.Server.TextTurnAsync("active-turn", "active child final answer", "child-a");
        history = await fixture.WaitForHistoryAsync(view, items => items.OfType<AgentActivityEvent>().Any(item => item.Kind == AgentActivityKind.Turn && item.ActivityId == "codex:child-a:active-turn" && item.Phase == AgentActivityPhase.Completed));

        var results = ToolResults(history).ToArray();
        Assert.AreEqual(1, results.Count(result => result.CallId == "codex:child-a:active-turn:earlier-item"), "Adopting active history must not wait on or synthesize a second completed result.");
        Assert.AreEqual(JsonSerializer.Serialize(observed.Result), JsonSerializer.Serialize(results.Single(result => result.CallId == observed.CallId).Result));
        Assert.AreEqual(1, results.Count(result => result.CallId == "codex:child-a:active-turn:unfinished-item" && result.Result.Origin == AgentToolResultOrigin.Observed && result.Result.Success));
        Assert.AreEqual(0, results.Count(result => result.Result.Origin == AgentToolResultOrigin.SyntheticRecovery));
        Assert.AreEqual(1, history.OfType<AgentContentCompletedEvent>().Count(item => item.Content == "active child final answer"));
        Assert.AreEqual(0, fixture.Executions.Count);
        Assert.AreEqual(0, fixture.Server.Requests("thread/start").Length);
        Assert.AreEqual(0, fixture.Server.Requests("turn/start").Length);
        Assert.AreEqual(0, fixture.Server.Requests("turn/interrupt").Length);
        Assert.AreEqual(0, fixture.Server.Requests("thread/inject_items").Length);
        Assert.AreEqual(2, fixture.Core.Factory.Connections.Count);
    }

    [TestMethod]
    public async Task DiscoveredCompletedChild_WithoutItsFirstLocalCheckpoint_RecoversTheNativeTranscriptOnce()
    {
        await using var fixture = new CodexNativeChildFixture();
        var preparing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.BeforePrepare = async (_, token) => { preparing.TrySetResult(); await Task.Delay(Timeout.Infinite, token); };
        await fixture.StartAsync();
        await fixture.AnnounceAsync("uncheckpointed-child", "thread-1", "completed-child-turn");
        await fixture.Server.ProveChildAsync("thread-1", "turn-1", "uncheckpointed-child");
        await preparing.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var durable = await fixture.WaitForBindingAsync("uncheckpointed-child");
        var binding = durable.Deserialize<AgentNativeSessionBinding>()!;
        await fixture.FinishRootAsync();
        var description = fixture.Server.NativeThreads["uncheckpointed-child"].DeepClone().AsObject();
        await fixture.Core.Session.DisposeAsync();
        await fixture.Core.Executor.DisposeAsync();
        Assert.IsNull(await fixture.Core.Store.GetStateAsync(binding.SessionId));
        Assert.IsNull(await fixture.Core.Store.GetSessionSummaryAsync(binding.SessionId));
        Assert.AreEqual(0, (await fixture.Core.Store.ReadEventsAsync(binding.SessionId)).Count);
        fixture.BeforePrepare = null;
        var resumeHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDuplicates = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Core.Factory.Configure = server =>
        {
            var command = ScriptedCodexServer.Command("completed-command", "completed", "native completed before local checkpoint");
            var answer = new JsonObject { ["type"] = "agentMessage", ["id"] = "native-final-answer", ["text"] = "recovered uncheckpointed child answer", ["phase"] = "final_answer" };
            var turn = ScriptedCodexServer.Turn("completed-child-turn", "completed", command, answer);
            description["turns"] = new JsonArray(turn.DeepClone());
            server.NativeThreads[binding.ThreadId] = description.DeepClone().AsObject();
            server.ThreadTurns[binding.ThreadId] = [turn];
            server.ThreadItems[binding.ThreadId] = [ScriptedCodexServer.ItemEntry(turn["id"]!.GetValue<string>(), command), ScriptedCodexServer.ItemEntry(turn["id"]!.GetValue<string>(), answer)];
            server.NativeItems.Add(ScriptedCodexServer.ItemEntry("turn-1", new JsonObject { ["type"] = "subAgentActivity", ["id"] = "spawn-uncheckpointed-child", ["agentThreadId"] = binding.ThreadId, ["agentPath"] = "root/uncheckpointed-child", ["kind"] = "started" }));
            server.OnRequest = async (fake, frame) =>
            {
                if (frame.GetProperty("method").GetString() == "thread/resume" && frame.GetProperty("params").GetProperty("threadId").GetString() == binding.ThreadId)
                {
                    resumeHeld.TrySetResult();
                    await releaseDuplicates.Task;
                    await fake.StartNativeTurnAsync("completed-child-turn", binding.ThreadId);
                    await fake.ItemAsync("item/started", "completed-child-turn", command.DeepClone().AsObject(), binding.ThreadId);
                    await fake.ItemAsync("item/completed", "completed-child-turn", command.DeepClone().AsObject(), binding.ThreadId);
                    await fake.ItemAsync("item/completed", "completed-child-turn", answer.DeepClone().AsObject(), binding.ThreadId);
                    await fake.CompleteAsync("completed-child-turn", threadId: binding.ThreadId);
                }
                return false;
            };
        };
        await using var executor = new CodexTurnExecutor(fixture.Core.Factory.CreateOptions(controlTimeout: TimeSpan.FromSeconds(5)));
        await using var runtime = new AgentRuntime(new("codex-server"), "Codex App Server", new() { StateRootPath = fixture.Core.Path,
            Providers = [new() { Provider = fixture.Core.Context.Provider, TurnExecutor = executor }] });

        await using var root = await runtime.ResumeSessionAsync("session", new() { ProviderKey = "codex-server", NativeChildren = fixture.Host, OnPermissionRequest = DenyAsync });
        var view = await fixture.WaitForViewAsync(binding.ThreadId);
        try
        {
            await resumeHeld.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var atAttachment = await view.GetHistoryAsync();
            Assert.AreEqual(1, atAttachment.OfType<AgentContentCompletedEvent>().Count(item => item.ContentId == "codex:uncheckpointed-child:completed-child-turn:native-final-answer" && item.Content == "recovered uncheckpointed child answer"), "Completed native history must be reconciled before exposing the child even when it has no local checkpoint.");
            Assert.AreEqual(0, fixture.Executions.Count);
        }
        finally { releaseDuplicates.TrySetResult(); }
        await fixture.Server.Client.AccountReadAsync(new());
        await fixture.Server.StartNativeTurnAsync("verification-turn", binding.ThreadId);
        var reply = await fixture.Server.ToolAsync("verification-reply", "verification-call", "verification-turn", "call_tool", CodexBridgeTests.Call("identify"), binding.ThreadId);
        Assert.AreEqual("child:" + binding.ThreadId, CodexBridgeTests.Output(reply));
        await fixture.FinishChildAsync(binding.ThreadId, "verification-turn", "new native child turn after reconciliation");
        var history = await view.GetHistoryAsync();
        var result = ToolResults(history).Single(item => item.CallId == "codex:uncheckpointed-child:completed-child-turn:completed-command");
        Assert.AreEqual(AgentToolResultOrigin.Observed, result.Result.Origin);
        Assert.IsTrue(result.Result.Success);
        StringAssert.Contains(result.Result.Items.OfType<AgentToolResultItem.Text>().Single().Value, "native completed before local checkpoint");
        Assert.AreEqual(1, history.OfType<AgentContentCompletedEvent>().Count(item => item.Content == "recovered uncheckpointed child answer"));
        Assert.AreEqual(0, history.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.userMessage"));
        Assert.AreEqual(1, fixture.Executions[binding.ThreadId]);
        CollectionAssert.AreEqual(new[] { "thread-1", "uncheckpointed-child" }, fixture.Server.Requests("thread/resume").Select(frame => frame.GetProperty("params").GetProperty("threadId").GetString()).ToArray());
        Assert.AreEqual(0, fixture.Server.Requests("thread/start").Length);
        Assert.AreEqual(0, fixture.Server.Requests("turn/start").Length);
        Assert.AreEqual(0, fixture.Server.Requests("thread/inject_items").Length);
    }

    private static bool ContainsInvocation(JsonElement binding, string callId, bool observed)
        => binding.TryGetProperty("Invocations", out var invocations) && invocations.EnumerateArray().Any(record => record.GetProperty("CallId").GetString() == callId &&
            (record.TryGetProperty("Result", out var result) && result.ValueKind != JsonValueKind.Null) == observed);

    private static IEnumerable<AgentMessagePart.ToolResult> ToolResults(IReadOnlyList<AgentEvent> history)
        => history.OfType<AgentRawEvent>().Where(item => item.BackendEventType == "local.toolMessage")
            .SelectMany(item => item.Raw.Deserialize(AgentJsonSerializerContext.Default.AgentConversationMessage)!.Parts.OfType<AgentMessagePart.ToolResult>());

    private static JsonObject NativeItem(string type, string id, string status, string output) => type switch
    {
        "commandExecution" => ScriptedCodexServer.Command(id, status, output),
        "fileChange" => new() { ["type"] = type, ["id"] = id, ["status"] = status, ["changes"] = new JsonArray(new JsonObject { ["path"] = "/workspace/native.txt", ["kind"] = new JsonObject { ["type"] = "add" }, ["diff"] = "+" + output }) },
        _ => new() { ["type"] = type, ["id"] = id, ["status"] = status, ["server"] = "native-server", ["tool"] = "native-tool", ["arguments"] = new JsonObject(),
            ["result"] = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = output }) } },
    };

    private static async Task RequireAsync(Func<bool> condition, string message)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { while (!condition()) await Task.Delay(1, deadline.Token); }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { Assert.Fail(message); }
    }

    private static Task<AgentPermissionDecision> DenyAsync(AgentPermissionRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.Deny));
}
