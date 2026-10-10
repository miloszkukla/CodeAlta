using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodeAlta.Agent.Codex.Tests;

[TestClass]
public sealed class CodexRetiredRootTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RetiredRootInitiatedTurn_DeniesHostEffectsAndKeepsItsRetainedProcessAlive(bool approval)
    {
        var permissionRequests = 0;
        await using var fixture = new CodexAgentHubFixture();
        var handle = await fixture.StartBackgroundSessionAsync(permission: (_, _) =>
        {
            permissionRequests++;
            return Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce));
        });
        var original = fixture.Server;
        await fixture.Hub.StopSessionAsync(handle.HandleId).WaitAsync(TimeSpan.FromSeconds(3));
        await original.Client.AccountReadAsync(new());

        await original.StartNativeTurnAsync("retired-initiated");
        var response = approval
            ? original.RequestHostAsync("retired-approval", "item/commandExecution/requestApproval", new JsonObject
            {
                ["threadId"] = "thread-1", ["turnId"] = "retired-initiated", ["itemId"] = "retired-command", ["startedAtMs"] = 100L, ["command"] = "must be denied", ["cwd"] = fixture.Path,
            })
            : original.ToolAsync("retired-tool", "retired-call", "retired-initiated", "call_tool", new JsonObject { ["name"] = "codex_native", ["arguments"] = new JsonObject() });
        await original.NotifyAsync("item/commandExecution/outputDelta", new JsonObject
        {
            ["threadId"] = "thread-1", ["turnId"] = "turn-1", ["itemId"] = "background-origin", ["delta"] = "output while denying retired effects",
        });
        var reply = await response.WaitAsync(TimeSpan.FromSeconds(1));

        if (approval) Assert.AreEqual("cancel", reply.GetProperty("result").GetProperty("decision").GetString());
        else Assert.IsFalse(reply.GetProperty("result").GetProperty("success").GetBoolean());
        await Task.Delay(400);
        await original.Client.AccountReadAsync(new());
        await original.CompleteAsync("retired-initiated");
        var final = ScriptedCodexServer.Command("background-origin", "completed", "original retained outcome");
        final["processId"] = "retained-process";
        await original.ItemAsync("item/completed", "turn-1", final);
        original.BackgroundTerminals.Clear();
        var history = await fixture.WaitForFinalAsync();

        Assert.AreEqual(0, permissionRequests);
        Assert.AreEqual(0, fixture.HostExecutions);
        Assert.AreEqual(1, history.OfType<AgentContentDeltaEvent>().Count(item => item.ContentId == "codex:thread-1:turn-1:background-origin:background:output" && item.Delta == "output while denying retired effects"));
        var outcome = history.OfType<AgentContentCompletedEvent>().Single(item => item.ContentId == "codex:thread-1:turn-1:background-origin:background:completed");
        Assert.AreEqual("completed", outcome.Details!.Value.GetProperty("status").GetString());
        Assert.AreEqual(1, history.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.toolMessage"));
        Assert.AreEqual(1, history.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.userMessage"));
        Assert.AreEqual(1, original.Requests("turn/start").Length);
        Assert.AreEqual(0, original.Requests("turn/steer").Length);
        Assert.AreEqual(0, original.Requests("thread/inject_items").Length);
        Assert.AreEqual(1, fixture.Factory.Connections.Count);
    }
}
