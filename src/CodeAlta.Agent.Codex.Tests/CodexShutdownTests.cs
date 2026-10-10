using System.Text.Json;
using CodeAlta.Agent.Runtime;

namespace CodeAlta.Agent.Codex.Tests;

[TestClass]
public sealed class CodexShutdownTests
{
    [TestMethod]
    public async Task ExplicitOwnerShutdown_CancelsAndJoinsAnActiveNativeCommand()
    {
        await using var fixture = new CodexAcceptanceFixture();
        fixture.Factory.Configure = server => server.OnTurn = (fake, _, turn) => fake.ItemAsync("item/started", turn, ScriptedCodexServer.Command("pending", "inProgress"));
        await fixture.CreateSessionAsync();
        var started = fixture.WaitForNativeToolAsync();
        var sending = fixture.Session!.SendAsync(new() { Input = AgentInput.Text("start native command") });
        await started;
        var executor = (CodexTurnExecutor)fixture.Provider.CreateTurnExecutor();

        await executor.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5));

        await ObserveShutdownFailureAsync(sending);
        await Assert.ThrowsAsync<IOException>(() => fixture.Server.Client.AccountReadAsync(new()));
        Assert.AreEqual(1, fixture.Server.Requests("turn/start").Length);
        Assert.AreEqual(1, fixture.Factory.Connections.Count);
        var result = (await fixture.Session.GetHistoryAsync()).OfType<AgentRawEvent>().Single(item => item.BackendEventType == "local.toolMessage")
            .Raw.Deserialize(AgentJsonSerializerContext.Default.AgentConversationMessage)!.Parts.OfType<AgentMessagePart.ToolResult>().Single().Result;
        Assert.IsFalse(result.Success);
        Assert.AreEqual(AgentToolResultOrigin.SyntheticRecovery, result.Origin);
    }

    [TestMethod]
    public async Task UncooperativeBridgeHandler_RetainsTheOwnerUntilItsOriginalWorkJoins()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executions = 0;
        await using var fixture = new CodexAcceptanceFixture();
        fixture.Factory.Configure = server => server.OnTurn = async (fake, _, turn) =>
        {
            await fake.ToolAsync("uncooperative", "uncooperative", turn, "call_tool", CodexBridgeTests.Call("count"));
        };
        await fixture.CreateSessionAsync([CodexBridgeTests.Tool("count", async (_, _) =>
        {
            executions++;
            entered.TrySetResult();
            await release.Task;
            return CodexBridgeTests.Result("original observed result");
        })], TimeSpan.FromMilliseconds(100));
        var sending = fixture.Session!.SendAsync(new() { Input = AgentInput.Text("run owned bridge action") });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var executor = (CodexTurnExecutor)fixture.Provider.CreateTurnExecutor();
        AgentDependencyRetentionException retained;

        try { retained = await Assert.ThrowsExactlyAsync<AgentDependencyRetentionException>(() => executor.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5))); }
        finally { release.TrySetResult(); }

        Assert.AreEqual("Codex runtime", retained.Operation);
        Assert.AreEqual("owner shutdown", retained.Stage);
        var original = retained.InnerExceptions.OfType<AgentDependencyRetentionException>().Single();
        Assert.AreEqual(fixture.Session.SessionId, original.Operation);
        Assert.AreEqual("run cleanup", original.Stage);
        Assert.IsInstanceOfType<CodexSession>(original.Dependencies);
        Assert.IsInstanceOfType<TimeoutException>(original.InnerExceptions.Single());
        Assert.AreEqual(1, executions);
        await ObserveShutdownFailureAsync(sending);
        await executor.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<IOException>(() => fixture.Server.Client.AccountReadAsync(new()));
        Assert.AreEqual(1, executions);
        Assert.AreEqual(0, fixture.Server.Frames.Count(frame => frame.TryGetProperty("result", out var result) && result.TryGetProperty("success", out var success) && success.GetBoolean()));
    }

    private static async Task ObserveShutdownFailureAsync(Task original)
    {
        try { await original.WaitAsync(TimeSpan.FromSeconds(5)); Assert.Fail("A shutdown owner cannot finish an active turn successfully."); }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }
}
