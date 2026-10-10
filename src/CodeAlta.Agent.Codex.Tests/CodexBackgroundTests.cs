using System.Text.Json;
using CodeAlta.Agent.Runtime;

namespace CodeAlta.Agent.Codex.Tests;

[TestClass]
public sealed class CodexBackgroundTests
{
    [TestMethod]
    public async Task CoreBackgroundTasks_PageNativeTerminalsAndRejectForeignStopTargets()
    {
        await using var fixture = new CodexAcceptanceFixture();
        fixture.Factory.Configure = server =>
        {
            server.PageSize = 1;
            server.BackgroundTerminals.Add(ScriptedCodexServer.Background("first"));
            server.BackgroundTerminals.Add(ScriptedCodexServer.Background("second"));
        };
        await fixture.CreateSessionAsync();
        await fixture.Session!.SendAsync(new() { Input = AgentInput.Text("run") });
        var background = (IAgentBackgroundTaskProvider)fixture.Session;
        var tasks = background.BackgroundTasks;

        CollectionAssert.AreEquivalent(new[] { "codex:thread-1:terminal:first", "codex:thread-1:terminal:second" }, tasks.Select(task => task.TaskId).ToArray());
        Assert.IsTrue(tasks.All(task => task.Kind == "command"));
        Assert.IsTrue(fixture.Server.Requests("thread/backgroundTerminals/list").Any(frame => frame.GetProperty("params").TryGetProperty("cursor", out var cursor) && cursor.GetString() == "1"));
        Assert.IsFalse(await background.StopBackgroundTaskAsync("codex:foreign:terminal:first"));
        Assert.AreEqual(0, fixture.Server.Requests("thread/backgroundTerminals/terminate").Length);
        Assert.AreEqual(2, background.BackgroundTasks.Count);
    }

    [TestMethod]
    public async Task ExplicitBackgroundTermination_ReportsStoppedOnlyForTheOwnedProcess()
    {
        await using var fixture = new CodexAcceptanceFixture();
        fixture.Factory.Configure = server =>
        {
            server.BackgroundTerminals.Add(ScriptedCodexServer.Background("owned-process"));
            server.BackgroundTerminals.Add(ScriptedCodexServer.Background("remaining-process"));
        };
        await fixture.CreateSessionAsync();
        await fixture.Session!.SendAsync(new() { Input = AgentInput.Text("run") });
        var ended = new TaskCompletionSource<AgentBackgroundTaskEnd>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = fixture.Session.Subscribe(item =>
        {
            if (item is AgentBackgroundTasksEvent update && update.Ended.SingleOrDefault(task => task.TaskId == "codex:thread-1:terminal:owned-process") is { } task) ended.TrySetResult(task);
        });
        var background = (IAgentBackgroundTaskProvider)fixture.Session;

        Assert.IsTrue(await background.StopBackgroundTaskAsync("codex:thread-1:terminal:owned-process"));

        var outcome = await ended.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(AgentBackgroundTaskOutcome.Stopped, outcome.Outcome);
        Assert.AreEqual("codex:thread-1:terminal:remaining-process", background.BackgroundTasks.Single().TaskId);
        var request = fixture.Server.Requests("thread/backgroundTerminals/terminate").Single().GetProperty("params");
        Assert.AreEqual("thread-1", request.GetProperty("threadId").GetString());
        Assert.AreEqual("owned-process", request.GetProperty("processId").GetString());
        Assert.IsFalse(await background.StopBackgroundTaskAsync("codex:thread-1:terminal:owned-process"));
        Assert.AreEqual(1, fixture.Server.Requests("thread/backgroundTerminals/terminate").Length);
    }

    [TestMethod]
    public async Task BackgroundCommand_ProjectsStableOriginatingNativeToolIdentity()
    {
        await using var fixture = new CodexAcceptanceFixture();
        fixture.Factory.Configure = server => server.OnTurn = async (fake, _, turn) =>
        {
            await fake.ItemAsync("item/started", turn, ScriptedCodexServer.Command("origin", "inProgress"));
            await fake.ItemAsync("item/completed", turn, ScriptedCodexServer.Command("origin", "completed", "running in background"));
            fake.BackgroundTerminals.Add(ScriptedCodexServer.Background("process", "origin"));
            await fake.TextTurnAsync(turn, "background started");
        };
        await fixture.CreateSessionAsync();

        await fixture.Session!.SendAsync(new() { Input = AgentInput.Text("start command") }).WaitAsync(TimeSpan.FromSeconds(5));

        var task = ((IAgentBackgroundTaskProvider)fixture.Session).BackgroundTasks.Single();
        Assert.AreEqual("codex:thread-1:turn-1:origin", task.ToolCallId);
        var observed = (await fixture.Session.GetHistoryAsync()).OfType<AgentRawEvent>().Where(item => item.BackendEventType == "local.assistantMessage")
            .Select(item => item.Raw.Deserialize(AgentJsonSerializerContext.Default.AgentConversationMessage)!).SelectMany(message => message.Parts).OfType<AgentMessagePart.ToolCall>().Single();
        Assert.AreEqual(observed.CallId, task.ToolCallId);
    }
}
