using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Agent.Runtime;

namespace CodeAlta.Agent.Codex.Tests;

[TestClass]
public sealed class CodexBridgeFailureTests
{
    [TestMethod]
    public async Task IntentCheckpointFailure_PreventsExecutionAndNativeReply()
    {
        await using var fixture = new BridgeFailureFixture();
        fixture.FailCommit = state => state.GetProperty("Invocations").GetArrayLength() != 0;
        var call = await fixture.StartAsync();

        var error = await Assert.ThrowsExactlyAsync<IOException>(() => fixture.Executor.BeforeToolAsync("session", call, CancellationToken.None).AsTask());

        Assert.AreEqual("Scripted durable commit failed.", error.Message);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => fixture.ResolveAsync(call));
        Assert.AreEqual(0, fixture.Executions);
        Assert.AreEqual(0, fixture.Committed!.Value.GetProperty("Invocations").GetArrayLength());
        Assert.IsFalse(fixture.Reply!.IsCompleted);
        Assert.AreEqual(0, fixture.Server.Frames.Count(frame => !frame.TryGetProperty("method", out _)));
    }

    [TestMethod]
    public async Task ResultCheckpointFailure_LeavesUncertainIntentAndPreventsAutomaticExecutionRetry()
    {
        await using var fixture = new BridgeFailureFixture();
        fixture.FailCommit = state => state.GetProperty("Invocations").EnumerateArray().Any(item => item.TryGetProperty("Result", out _));
        var call = await fixture.StartAsync();
        await fixture.Executor.BeforeToolAsync("session", call, CancellationToken.None);
        var result = await fixture.ResolveAsync(call);

        await Assert.ThrowsExactlyAsync<IOException>(() => fixture.Executor.AfterToolAsync("session", call, result, CancellationToken.None).AsTask());

        Assert.AreEqual(1, fixture.Executions);
        Assert.IsFalse(fixture.Committed!.Value.GetProperty("Invocations")[0].TryGetProperty("Result", out _));
        Assert.IsFalse(fixture.Reply!.IsCompleted);
        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => fixture.Executor.BeforeToolAsync("session", call, CancellationToken.None).AsTask());
        StringAssert.Contains(error.Message, "uncertain");
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => fixture.ResolveAsync(call));
        Assert.AreEqual(1, fixture.Executions);
    }

    [TestMethod]
    public async Task ResultConversionFailure_PreventsReplyAndAutomaticExecutionRetry()
    {
        await using var fixture = new BridgeFailureFixture
        {
            Result = new(true, [new AgentToolResultItem.LocalImage(Path.Combine(Path.GetTempPath(), "missing-codex-image-" + Guid.NewGuid().ToString("N") + ".png"), "image/png")]),
        };
        var call = await fixture.StartAsync();
        await fixture.Executor.BeforeToolAsync("session", call, CancellationToken.None);
        var result = await fixture.ResolveAsync(call);

        await Assert.ThrowsExactlyAsync<FileNotFoundException>(() => fixture.Executor.AfterToolAsync("session", call, result, CancellationToken.None).AsTask());

        Assert.AreEqual(1, fixture.Executions);
        Assert.IsFalse(fixture.Committed!.Value.GetProperty("Invocations")[0].TryGetProperty("Result", out _));
        Assert.IsFalse(fixture.Reply!.IsCompleted);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => fixture.Executor.BeforeToolAsync("session", call, CancellationToken.None).AsTask());
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => fixture.ResolveAsync(call));
        Assert.AreEqual(1, fixture.Executions);
    }

    [TestMethod]
    public async Task ReplyWriteFailure_PreservesObservedResultWithoutRepeatingExecution()
    {
        await using var fixture = new BridgeFailureFixture();
        var call = await fixture.StartAsync();
        await fixture.Executor.BeforeToolAsync("session", call, CancellationToken.None);
        var result = await fixture.ResolveAsync(call);
        fixture.Server.FailResponseWrites = true;

        await Assert.ThrowsExactlyAsync<IOException>(() => fixture.Executor.AfterToolAsync("session", call, result, CancellationToken.None).AsTask());

        var record = fixture.Committed!.Value.GetProperty("Invocations")[0];
        Assert.IsTrue(record.GetProperty("Result").GetProperty("Success").GetBoolean());
        Assert.IsFalse(record.GetProperty("ReplyWritten").GetBoolean());
        Assert.IsFalse(fixture.Reply!.IsCompleted);
        await fixture.Executor.BeforeToolAsync("session", call, CancellationToken.None);
        Assert.AreEqual("observed once", (await fixture.ResolveAsync(call)).Items.OfType<AgentToolResultItem.Text>().Single().Value);
        Assert.AreEqual(1, fixture.Executions);
        fixture.Server.FailResponseWrites = false;
    }

    [TestMethod]
    public async Task CanceledRun_PreventsBridgeExecutionThroughAStaleHandle()
    {
        await using var fixture = new BridgeFailureFixture();
        var call = await fixture.StartAsync();
        await fixture.Executor.BeforeToolAsync("session", call, CancellationToken.None);

        await fixture.RunLifetime.CancelAsync();

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => fixture.ResolveAsync(call));
        Assert.AreEqual(0, fixture.Executions);
        Assert.IsFalse(fixture.Reply!.IsCompleted);
    }
}

internal sealed class BridgeFailureFixture : IAsyncDisposable
{
    internal ScriptedCodexFactory Factory { get; } = new();
    internal CodexTurnExecutor Executor { get; }
    internal CancellationTokenSource RunLifetime { get; } = new();
    internal Func<JsonElement, bool>? FailCommit { get; set; }
    internal JsonElement? Committed { get; private set; }
    internal Task<JsonElement>? Reply { get; private set; }
    internal ScriptedCodexServer Server => Factory.Connections.Single();
    internal AgentToolResult Result { get; set; } = CodexBridgeTests.Result("observed once");
    internal int Executions { get; private set; }
    private readonly AgentRunTools _tools = new();

    internal BridgeFailureFixture()
    {
        Executor = new(Factory.CreateOptions());
        _tools.Set([CodexBridgeTests.Tool("count", (_, _) => { Executions++; return Task.FromResult(Result); })]);
        Executor.AttachRun(new("session", new("run"), static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)), null)
        {
            RunTools = _tools, ExecutionToken = RunLifetime.Token,
        });
        Factory.Configure = server => server.OnTurn = (fake, _, turn) =>
        {
            Reply = fake.ToolAsync("bridge", "call", turn, "call_tool", CodexBridgeTests.Call("count"));
            return Task.CompletedTask;
        };
    }

    internal async Task<AgentMessagePart.ToolCall> StartAsync()
    {
        var request = CodexTurnExecutorTests.Request([CodexTurnExecutorTests.User("run")]) with
        {
            CommitProviderCheckpoint = (_, state, _) =>
            {
                if (FailCommit?.Invoke(state) == true) return ValueTask.FromException(new IOException("Scripted durable commit failed."));
                Committed = state.Clone();
                return ValueTask.CompletedTask;
            },
        };
        var response = await CodexTurnExecutorTests.ExecuteAsync(Executor, request);
        return response.AssistantMessage.Parts.OfType<AgentMessagePart.ToolCall>().Single();
    }
    internal Task<AgentToolResult> ResolveAsync(AgentMessagePart.ToolCall call)
        => Executor.ResolveTool("session", call, null)!.Handler(new(new("codex-server"), "session", call.CallId, call.Name, call.Arguments) { RunTools = _tools }, CancellationToken.None);

    public async ValueTask DisposeAsync()
    {
        await Executor.EndRunAsync("session", new("run"));
        await Executor.DisposeAsync();
        await Factory.DisposeAsync();
        RunLifetime.Dispose();
    }
}
