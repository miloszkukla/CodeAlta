using System.Text.Json.Nodes;
using CodeAlta.Agent.Runtime;

namespace CodeAlta.Agent.Codex.Tests;

[TestClass]
public sealed class CodexNativeChildDesktopControlsTests
{
    [TestMethod]
    public async Task NativeChildBackgroundControl_ListsAndStopsOnlyItsOriginalOwnedTerminal()
    {
        await using var fixture = new CodexNativeChildFixture();
        await fixture.StartAsync();
        var rootTerminal = ScriptedCodexServer.Background("root-process", "root-origin");
        var rootPresent = true;
        var finalSent = false;
        fixture.Server.OnRequest = async (fake, frame) =>
        {
            if (frame.GetProperty("method").GetString() != "thread/backgroundTerminals/list") return false;
            var thread = frame.GetProperty("params").GetProperty("threadId").GetString();
            await fake.ReplyAsync(frame, new JsonObject { ["data"] = thread == "child-a" ? new JsonArray(fake.BackgroundTerminals.Select(item => (JsonNode)item.DeepClone()).ToArray()) : rootPresent ? new JsonArray(rootTerminal.DeepClone()) : new JsonArray(), ["nextCursor"] = null });
            return true;
        };
        try
        {
            await fixture.AttachAsync("child-a", "thread-1", "turn-1", "child-turn");
            var view = fixture.Views["child-a"];
            Assert.IsInstanceOfType<IAgentBackgroundTaskProvider>(view);
            var background = (IAgentBackgroundTaskProvider)view;
            var command = ScriptedCodexServer.Command("child-origin", "inProgress");
            command["processId"] = "child-process";
            fixture.Server.BackgroundTerminals.Add(ScriptedCodexServer.Background("child-process", "child-origin"));
            await fixture.Server.ItemAsync("item/started", "child-turn", command, "child-a");
            await fixture.FinishChildAsync("child-a", "child-turn", "child has a retained terminal");
            await fixture.WaitForHistoryAsync(view, events => events.OfType<AgentActivityEvent>().Any(item => item.Kind == AgentActivityKind.Turn && item.Phase == AgentActivityPhase.Completed));
            var task = background.BackgroundTasks.Single();
            Assert.AreEqual("codex:child-a:terminal:child-process", task.TaskId);
            Assert.AreEqual("codex:child-a:child-turn:child-origin", task.ToolCallId);
            Assert.IsFalse(await background.StopBackgroundTaskAsync("codex:thread-1:terminal:root-process"));
            Assert.AreEqual(0, fixture.Server.Requests("thread/backgroundTerminals/terminate").Length);
            var stopped = new TaskCompletionSource<AgentBackgroundTaskEnd>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var subscription = view.Subscribe(item =>
            {
                if (item is AgentBackgroundTasksEvent update && update.Ended.SingleOrDefault(end => end.TaskId == task.TaskId) is { } end) stopped.TrySetResult(end);
            });

            Assert.IsTrue(await background.StopBackgroundTaskAsync(task.TaskId));
            Assert.IsFalse(stopped.Task.IsCompleted, "Termination acknowledgement must retain the command until its observed final item.");
            var final = ScriptedCodexServer.Command("child-origin", "completed", "observed stopped process exit");
            final["processId"] = "child-process";
            await fixture.Server.ItemAsync("item/completed", "child-turn", final, "child-a");
            finalSent = true;
            Assert.AreEqual(AgentBackgroundTaskOutcome.Stopped, (await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5))).Outcome);
            var stop = fixture.Server.Requests("thread/backgroundTerminals/terminate").Single().GetProperty("params");
            Assert.AreEqual("child-a", stop.GetProperty("threadId").GetString());
            Assert.AreEqual("child-process", stop.GetProperty("processId").GetString());
            Assert.IsFalse(await background.StopBackgroundTaskAsync(task.TaskId));
            Assert.AreEqual(1, fixture.Server.Requests("thread/backgroundTerminals/terminate").Length);
            await fixture.WaitForHistoryAsync(view, events => events.OfType<AgentContentCompletedEvent>().Any(item => item.ContentId == "codex:child-a:child-turn:child-origin:background:completed"));
            await fixture.Server.Client.AccountReadAsync(new());
            Assert.AreEqual(0, fixture.Executions.Count);
            Assert.AreEqual(0, fixture.RootExecutions);
            fixture.AssertPassiveViews();
        }
        finally
        {
            rootPresent = false;
            if (!finalSent)
            {
                var final = ScriptedCodexServer.Command("child-origin", "completed", "observed stopped process exit");
                final["processId"] = "child-process";
                await fixture.Server.ItemAsync("item/completed", "child-turn", final, "child-a");
            }
            fixture.Server.BackgroundTerminals.Clear();
            await fixture.FinishRootAsync();
        }
    }

    [TestMethod]
    public async Task NativeChildUsage_PublishesOnlyAfterItsOwnJournalStateAndSummaryAreDurable()
    {
        await using var fixture = new CodexNativeChildFixture();
        var committing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await fixture.StartAsync(beforeState: async state =>
        {
            if (state.SessionId == "session" || state.Usage?.CurrentTokens != 120) return;
            committing.TrySetResult();
            await release.Task;
        });
        await fixture.AttachAsync("child-a", "thread-1", "turn-1", "child-turn");
        var view = fixture.Views["child-a"];
        var published = new TaskCompletionSource<AgentSessionUpdateEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = view.Subscribe(item => { if (item is AgentSessionUpdateEvent { Kind: AgentSessionUpdateKind.UsageUpdated } update) published.TrySetResult(update); });
        var tokens = new JsonObject { ["inputTokens"] = 120, ["outputTokens"] = 14, ["cachedInputTokens"] = 70, ["reasoningOutputTokens"] = 5, ["totalTokens"] = 134 };
        try
        {
            await fixture.Server.NotifyAsync("thread/tokenUsage/updated", new JsonObject { ["threadId"] = "child-a", ["turnId"] = "child-turn", ["tokenUsage"] = new JsonObject { ["last"] = tokens.DeepClone(), ["total"] = tokens, ["modelContextWindow"] = 4000 } });
            await fixture.Server.TextTurnAsync("child-turn", "child usage answer", "child-a");
            await committing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsFalse(published.Task.IsCompleted, "A child usage update must not publish before state and summary persistence.");
            Assert.IsNull((await fixture.Core.Store.GetStateAsync(view.SessionId))!.Usage);
            Assert.IsNull((await fixture.Core.Store.GetSessionSummaryAsync(view.SessionId))!.Usage);
            await fixture.FinishRootAsync();
            var rootState = (await fixture.Core.Store.GetStateAsync("session"))!.Usage;
            var rootSummary = (await fixture.Core.Store.GetSessionSummaryAsync("session"))!.Usage;
            await fixture.Server.Client.AccountReadAsync(new());
            release.TrySetResult();
            var update = await published.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(view.SessionId, update.SessionId);
            Assert.AreEqual("codex:child-a:child-turn", update.RunId?.Value);
            Assert.IsNotNull(update.Usage);
            Assert.AreEqual(120L, update.Usage.CurrentTokens);
            Assert.AreEqual(4000L, update.Usage.TokenLimit);
            Assert.AreEqual(14L, update.Usage.LastOperation!.OutputTokens);
            Assert.AreEqual(70L, update.Usage.LastOperation.CachedInputTokens);
            Assert.AreEqual(5L, update.Usage.LastOperation.ReasoningTokens);
            Assert.AreEqual(AgentUsageSource.CodexSessionTokenUsageUpdated, update.Usage.Source);
            var state = (await fixture.Core.Store.GetStateAsync(view.SessionId))!;
            var summary = (await fixture.Core.Store.GetSessionSummaryAsync(view.SessionId))!;
            Assert.AreEqual(120L, state.Usage!.CurrentTokens);
            Assert.AreEqual(4000L, summary.Usage!.TokenLimit);
            Assert.AreEqual(14L, summary.Usage.LastOperation!.OutputTokens);
            Assert.AreEqual(1, (await view.GetHistoryAsync()).OfType<AgentSessionUpdateEvent>().Count(item => item.Kind == AgentSessionUpdateKind.UsageUpdated && item.RunId == update.RunId));
            var rootStateAfter = (await fixture.Core.Store.GetStateAsync("session"))!.Usage;
            var rootSummaryAfter = (await fixture.Core.Store.GetSessionSummaryAsync("session"))!.Usage;
            Assert.AreEqual((rootState?.CurrentTokens, rootState?.TokenLimit, rootState?.Source), (rootStateAfter?.CurrentTokens, rootStateAfter?.TokenLimit, rootStateAfter?.Source));
            Assert.AreEqual((rootSummary?.CurrentTokens, rootSummary?.TokenLimit, rootSummary?.Source), (rootSummaryAfter?.CurrentTokens, rootSummaryAfter?.TokenLimit, rootSummaryAfter?.Source));
            Assert.AreEqual(0, fixture.Executions.Count);
            fixture.AssertPassiveViews();
        }
        finally { release.TrySetResult(); await fixture.FinishRootAsync(); }
    }
}
