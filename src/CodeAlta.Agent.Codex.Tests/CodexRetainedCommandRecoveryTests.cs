using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Agent.Runtime;

namespace CodeAlta.Agent.Codex.Tests;

[TestClass]
public sealed class CodexRetainedCommandRecoveryTests
{
    [TestMethod]
    [DataRow("completed", 0)]
    [DataRow("failed", 7)]
    public async Task FreshRecovery_FinalCommandProjectsOnceWithoutReplacingTheRunningSnapshot(string status, int exitCode)
    {
        await using var fixture = new CodexRecoveryFixture();
        await InitializeRunningAsync(fixture);
        fixture.Factory.Configure = server => fixture.History(server, Command(status, exitCode));

        var recovered = await fixture.RecoverAsync();

        AssertRecoveredFinal(fixture, recovered, status, exitCode);
        await fixture.Executor.DisposeAsync();
        var context = fixture.Context with { State = recovered.State, History = await fixture.Store.ReadEventsAsync("session") };
        await using var fresh = new CodexTurnExecutor(fixture.Factory.CreateOptions());

        var second = await fresh.RecoverAsync(context, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        AssertRecoveredFinal(fixture, second, status, exitCode);
        Assert.AreEqual(2, fixture.Factory.Connections.Count);
        Assert.AreEqual(2, fixture.Factory.Connections.Sum(server => server.Requests("thread/resume").Length));
        Assert.AreEqual(0, fixture.Factory.Connections.Sum(server => server.Requests("turn/start").Length));
        Assert.AreEqual(0, fixture.Factory.Connections.Sum(server => server.Requests("thread/inject_items").Length));
    }

    [TestMethod]
    public async Task RecoveryFinalJournalBeforeCheckpointFailure_FreshProcessDoesNotDuplicateTheOutcome()
    {
        await using var fixture = new CodexRecoveryFixture();
        await InitializeRunningAsync(fixture);
        fixture.Factory.Configure = server => fixture.History(server, Command("failed", 9));
        fixture.Context = fixture.Context with { Store = new FaultingCodexJournalStore(fixture.Store)
        {
            FailAppend = events => events.OfType<AgentRawEvent>().Where(item => item.BackendEventType == "codex.ownerCheckpoint")
                .Any(item => item.Raw.GetProperty("Binding").GetProperty("RetainedCommands").EnumerateArray().Any(command => command.GetProperty("FinalObserved").GetBoolean())),
        } };

        var error = await Assert.ThrowsExactlyAsync<IOException>(() => fixture.RecoverAsync());

        Assert.AreEqual("Scripted recovery persistence failed.", error.Message);
        var committed = await fixture.Store.ReadEventsAsync("session");
        Assert.AreEqual(1, committed.OfType<AgentContentCompletedEvent>().Count(item => item.ContentId == CallId + ":background:completed"));
        await fixture.Executor.DisposeAsync();
        var context = fixture.Context with { Store = fixture.Store, History = committed };
        await using var fresh = new CodexTurnExecutor(fixture.Factory.CreateOptions());

        var recovered = await fresh.RecoverAsync(context, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        AssertRecoveredFinal(fixture, recovered, "failed", 9);
        Assert.AreEqual(0, fixture.Factory.Connections.Sum(server => server.Requests("turn/start").Length));
        Assert.AreEqual(0, fixture.Factory.Connections.Sum(server => server.Requests("thread/inject_items").Length));
    }

    [TestMethod]
    public async Task FreshRecovery_UnfinishedCommandRemainsOwnedUntilItsObservedLateOutcome()
    {
        await using var fixture = new CodexRecoveryFixture();
        await InitializeRunningAsync(fixture);
        fixture.Factory.Configure = server =>
        {
            fixture.History(server, Command("inProgress"));
            server.NativeItems.Last()["completedAtMs"] = null;
            server.BackgroundTerminals.Add(ScriptedCodexServer.Background("retained-process", "retained-item"));
        };

        var recovered = await fixture.RecoverAsync();

        await fixture.AssertBlockedContinuationAsync(recovered, "no observed final outcome");
        Assert.IsFalse(fixture.ReadBinding(recovered.State).RetainedCommands.Single().FinalObserved);
        await fixture.Server.Client.AccountReadAsync(new());
        await fixture.Server.NotifyAsync("item/commandExecution/outputDelta", new JsonObject { ["threadId"] = "thread-1", ["turnId"] = "turn-1", ["itemId"] = "retained-item", ["delta"] = "recovered late output" });
        await fixture.Server.ItemAsync("item/completed", "turn-1", Command("failed", 11));
        fixture.Server.BackgroundTerminals.Clear();
        var history = await WaitForFinalAsync(fixture);

        Assert.AreEqual(1, history.OfType<AgentContentDeltaEvent>().Count(item => item.ContentId == CallId + ":background:output" && item.Delta == "recovered late output"));
        var final = history.OfType<AgentContentCompletedEvent>().Single(item => item.ContentId == CallId + ":background:completed");
        Assert.AreEqual(11, final.Details!.Value.GetProperty("exitCode").GetInt32());
        AssertRunningSnapshot(history);
        Assert.AreEqual(0, fixture.Server.Requests("turn/start").Length);
        Assert.AreEqual(0, fixture.Server.Requests("thread/inject_items").Length);
        Assert.AreEqual(1, fixture.Factory.Connections.Count);
    }

    [TestMethod]
    public async Task FreshRecovery_MissingRetainedCommandBlocksWithoutRepeatingItsEffect()
    {
        await using var fixture = new CodexRecoveryFixture();
        await InitializeRunningAsync(fixture);
        fixture.Factory.Configure = server => fixture.History(server);

        var recovered = await fixture.RecoverAsync();

        await fixture.AssertBlockedContinuationAsync(recovered, "missing from native history");
        AssertRunningSnapshot(recovered.History);
        Assert.AreEqual(0, recovered.History.OfType<AgentContentCompletedEvent>().Count(item => item.ContentId == CallId + ":background:completed"));
        Assert.AreEqual(0, fixture.Server.Requests("turn/start").Length);
        Assert.AreEqual(0, fixture.Server.Requests("thread/inject_items").Length);
    }

    private const string CallId = "codex:thread-1:turn-1:retained-item";

    private static JsonObject Command(string status, int? exitCode = null)
    {
        var command = ScriptedCodexServer.Command("retained-item", status, status == "inProgress" ? "" : "recovered final output");
        command["processId"] = "retained-process";
        command["exitCode"] = exitCode;
        return command;
    }

    private static Task InitializeRunningAsync(CodexRecoveryFixture fixture)
    {
        var call = new AgentMessagePart.ToolCall(CallId, "codex_native", JsonDocument.Parse(Command("inProgress").ToJsonString()).RootElement.Clone());
        var result = new AgentToolResult(true, [new AgentToolResultItem.Text("persisted native running snapshot")]);
        IReadOnlyList<AgentEvent> history = [.. fixture.UserHistory(),
            Message("local.assistantMessage", new(AgentConversationRole.Assistant, [call])),
            Message("local.toolMessage", new(AgentConversationRole.Tool, [new AgentMessagePart.ToolResult(CallId, result)]))];
        return fixture.InitializeAsync(fixture.Binding() with { RetainedCommands = [new(CallId, "turn-1", "retained-item", "retained-process")] }, history);
    }

    private static AgentRawEvent Message(string type, AgentConversationMessage message)
        => new(new("codex-server"), "session", DateTimeOffset.UtcNow, type, JsonSerializer.SerializeToElement(message, AgentJsonSerializerContext.Default.AgentConversationMessage));

    private static void AssertRecoveredFinal(CodexRecoveryFixture fixture, AgentProviderRecoveryResult recovered, string status, int exitCode)
    {
        Assert.IsTrue(fixture.ReadBinding(recovered.State).RetainedCommands.Single().FinalObserved);
        Assert.IsNull(fixture.ReadBinding(recovered.State).RecoveryBlockedReason);
        var final = recovered.History.OfType<AgentContentCompletedEvent>().Single(item => item.ContentId == CallId + ":background:completed");
        Assert.AreEqual(CallId, final.ParentActivityId);
        Assert.AreEqual(AgentContentKind.ToolOutput, final.Kind);
        Assert.AreEqual(status, final.Details!.Value.GetProperty("status").GetString());
        Assert.AreEqual(exitCode, final.Details.Value.GetProperty("exitCode").GetInt32());
        Assert.AreEqual("recovered final output", final.Content);
        Assert.AreEqual(1, recovered.History.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "codex.backgroundOutcome"));
        AssertRunningSnapshot(recovered.History);
    }

    private static void AssertRunningSnapshot(IReadOnlyList<AgentEvent> history)
    {
        var result = history.OfType<AgentRawEvent>().Where(item => item.BackendEventType == "local.toolMessage")
            .SelectMany(item => item.Raw.Deserialize(AgentJsonSerializerContext.Default.AgentConversationMessage)!.Parts.OfType<AgentMessagePart.ToolResult>()).Single(item => item.CallId == CallId);
        Assert.IsTrue(result.Result.Success);
        Assert.AreEqual(AgentToolResultOrigin.Observed, result.Result.Origin);
        Assert.AreEqual("persisted native running snapshot", result.Result.Items.OfType<AgentToolResultItem.Text>().Single().Value);
    }

    private static async Task<IReadOnlyList<AgentEvent>> WaitForFinalAsync(CodexRecoveryFixture fixture)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var history = await fixture.Store.ReadEventsAsync("session", deadline.Token);
            if (history.OfType<AgentContentCompletedEvent>().Any(item => item.ContentId == CallId + ":background:completed")) return history;
            await Task.Delay(1, deadline.Token);
        }
    }
}
