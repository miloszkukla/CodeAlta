using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Agent.Runtime;
using CodeAlta.Codex;

namespace CodeAlta.Agent.Codex.Tests;

[TestClass]
public sealed class CodexEarlyBindingTests
{
    [TestMethod]
    public async Task RootLifecycleBeforeStartReply_IsStagedAndForeignRequestIsExplicitlyDenied()
    {
        await using var fixture = new CodexReviewCoreFixture();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<JsonElement>? foreign = null;
        var executions = 0;
        fixture.Factory.Configure = server =>
        {
            server.OnRequest = async (fake, frame) =>
            {
                if (frame.GetProperty("method").GetString() != "thread/start") return false;
                await fake.NotifyAsync("thread/status/changed", new JsonObject { ["threadId"] = fake.ThreadId, ["status"] = new JsonObject { ["type"] = "idle" } });
                await fake.NotifyAsync("thread/name/updated", new JsonObject { ["threadId"] = fake.ThreadId, ["threadName"] = "early root" });
                fake.DescribeChild("foreign", "another-root", fixture.Path, "another-session");
                foreign = fake.ToolAsync("early-foreign", "foreign-effect", "foreign-turn", "call_tool", CodexBridgeTests.Call("effect"), "foreign");
                entered.TrySetResult();
                await release.Task;
                await fake.ReplyAsync(frame, RootResponse(fake.ThreadId));
                return true;
            };
            server.OnTurn = async (fake, _, turn) =>
            {
                await fake.ToolAsync("root-effect", "root-effect", turn, "call_tool", CodexBridgeTests.Call("effect"));
                await fake.TextTurnAsync(turn, "root final");
            };
        };
        await fixture.CreateAsync(tools: [CodexBridgeTests.Tool("effect", (_, _) => { Interlocked.Increment(ref executions); return Task.FromResult(CodexBridgeTests.Result("root observed")); })]);
        var sending = fixture.Session.SendAsync(new() { Input = AgentInput.Text("first input") });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            await Task.Delay(50);
            Assert.AreEqual(0, executions, "Unbound early traffic cannot execute a root or foreign effect.");
            Assert.IsFalse(foreign!.IsCompleted, "An early foreign request must wait for a durable root identity before ownership resolution.");
        }
        finally { release.TrySetResult(); }
        await sending.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.IsFalse((await foreign!.WaitAsync(TimeSpan.FromSeconds(5))).GetProperty("result").GetProperty("success").GetBoolean(), "The queued foreign request must receive an explicit denial rather than disappear.");
        Assert.AreEqual(1, executions, "Only the post-binding root request may execute.");
        Assert.AreEqual("thread-1", (await fixture.Store.GetStateAsync("session"))!.ProviderSessionId);
        var history = await fixture.Session.GetHistoryAsync();
        Assert.AreEqual(1, history.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.toolMessage"));
        Assert.AreEqual("root final", CodexNativeLiveFixture.LastAnswer(history));
        Assert.AreEqual(1, fixture.Server.Requests("thread/start").Length);
        Assert.AreEqual(1, fixture.Server.Requests("turn/start").Length);
        await fixture.Server.Client.AccountReadAsync(new());
    }

    [TestMethod]
    public async Task FailedInitialBinding_DoesNotReplyToOrExecuteStagedRequests()
    {
        await using var fixture = new CodexReviewCoreFixture();
        var executions = 0;
        fixture.Factory.Configure = server => server.OnRequest = async (fake, frame) =>
        {
            if (frame.GetProperty("method").GetString() != "thread/start") return false;
            await fake.NotifyAsync("thread/status/changed", new JsonObject { ["threadId"] = fake.ThreadId, ["status"] = new JsonObject { ["type"] = "idle" } });
            await fake.SendAsync(new JsonObject
            {
                ["id"] = "failed-binding-effect", ["method"] = "item/tool/call",
                ["params"] = new JsonObject { ["threadId"] = "foreign", ["turnId"] = "foreign-turn", ["callId"] = "effect", ["namespace"] = "codealta", ["tool"] = "call_tool", ["arguments"] = CodexBridgeTests.Call("effect") },
            });
            await fake.ErrorAsync(frame, -32000, "scripted binding failure");
            return true;
        };
        await fixture.CreateAsync(tools: [CodexBridgeTests.Tool("effect", (_, _) => { Interlocked.Increment(ref executions); return Task.FromResult(CodexBridgeTests.Result("unexpected effect")); })]);

        await Assert.ThrowsExactlyAsync<CodexRpcException>(() => fixture.Session.SendAsync(new() { Input = AgentInput.Text("cannot bind") }).WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.AreEqual(0, executions);
        Assert.AreEqual(0, fixture.Server.Requests("turn/start").Length);
        Assert.AreEqual(0, fixture.Server.Frames.Count(item => !item.TryGetProperty("method", out _) && item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() == "failed-binding-effect"));
        Assert.IsNull((await fixture.Store.GetStateAsync("session"))!.ProviderSessionId);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EarlyTraffic_WaitsForTheInitialBindingCheckpointAndWakesWithoutAnotherNativeFrame(bool failCheckpoint)
    {
        await using var fixture = new CodexReviewCoreFixture();
        var checkpoint = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var turnStart = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var threadRead = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<JsonElement>? foreign = null;
        var executions = 0;
        var blocked = false;
        fixture.Factory.Configure = server => server.OnRequest = async (fake, frame) =>
        {
            switch (frame.GetProperty("method").GetString())
            {
                case "thread/start":
                    await fake.NotifyAsync("thread/status/changed", new JsonObject { ["threadId"] = fake.ThreadId, ["status"] = new JsonObject { ["type"] = "idle" } });
                    fake.DescribeChild("foreign", "another-root", fixture.Path, "another-session");
                    foreign = fake.ToolAsync("early-supported", "effect", "foreign-turn", "call_tool", CodexBridgeTests.Call("effect"), "foreign");
                    await fake.ReplyAsync(frame, RootResponse(fake.ThreadId));
                    return true;
                case "turn/start":
                    turnStart.TrySetResult(frame);
                    return true;
                case "thread/read":
                    if (frame.GetProperty("params").GetProperty("threadId").GetString() != "foreign") return false;
                    threadRead.TrySetResult(frame);
                    return true;
                default: return false;
            }
        };
        await fixture.CreateAsync(tools: [CodexBridgeTests.Tool("effect", (_, _) => { Interlocked.Increment(ref executions); return Task.FromResult(CodexBridgeTests.Result("unexpected")); })], beforeState: async state =>
        {
            if (blocked || state.ProviderSessionId is null) return;
            blocked = true;
            checkpoint.TrySetResult();
            await release.Task;
            if (failCheckpoint) throw new IOException("Initial binding persistence failed.");
        });
        var sending = fixture.Session.SendAsync(new() { Input = AgentInput.Text("startup input") });
        await checkpoint.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            await Task.Delay(50);
            Assert.IsFalse(foreign!.IsCompleted);
            Assert.AreEqual(0, executions);
            Assert.AreEqual(0, fixture.Server.Requests("thread/read").Length);
            Assert.AreEqual(0, fixture.Server.Requests("turn/start").Length);
            Assert.IsNull((await fixture.Store.GetStateAsync("session"))!.ProviderSessionId);
        }
        finally { release.TrySetResult(); }
        if (failCheckpoint)
        {
            var error = await Assert.ThrowsExactlyAsync<IOException>(() => sending.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.AreEqual("Initial binding persistence failed.", error.Message);
            Assert.AreEqual(0, fixture.Server.Requests("turn/start").Length);
            Assert.AreEqual(0, fixture.Server.Frames.Count(item => !item.TryGetProperty("method", out _) && item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() == "early-supported"));
            Assert.AreEqual(0, fixture.Server.Requests("thread/read").Length);
        }
        else
        {
            var read = await threadRead.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual("foreign", read.GetProperty("params").GetProperty("threadId").GetString(), "The binding gate must wake the staged request without relying on any later native frame.");
            await fixture.Server.ReplyAsync(read, new JsonObject { ["thread"] = fixture.Server.NativeThreads["foreign"].DeepClone() });
            var reply = await foreign!.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsFalse(reply.GetProperty("result").GetProperty("success").GetBoolean(), "Unverified ancestry must explicitly deny the queued host effect while turn/start remains held.");
            var start = await turnStart.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await fixture.Server.ReplyAsync(start, new JsonObject { ["turn"] = ScriptedCodexServer.Turn("turn-1", "inProgress") });
            await fixture.Server.TextTurnAsync("turn-1", "gate released");
            await sending.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual("gate released", CodexNativeLiveFixture.LastAnswer(await fixture.Session.GetHistoryAsync()));
        }
        Assert.AreEqual(0, executions);
    }

    [TestMethod]
    public async Task EarlyFrameOverflow_ClosesTheConnectionWithoutStartingATurnOrExecutingEffects()
    {
        await using var fixture = new CodexReviewCoreFixture();
        var executions = 0;
        fixture.Factory.Configure = server => server.OnRequest = async (fake, frame) =>
        {
            if (frame.GetProperty("method").GetString() != "thread/start") return false;
            for (var index = 0; index < 1025; index++)
                await fake.NotifyAsync("thread/status/changed", new JsonObject { ["threadId"] = fake.ThreadId, ["status"] = new JsonObject { ["type"] = "idle" } });
            return true;
        };
        await fixture.CreateAsync(tools: [CodexBridgeTests.Tool("effect", (_, _) => { Interlocked.Increment(ref executions); return Task.FromResult(CodexBridgeTests.Result("unexpected")); })]);

        await Assert.ThrowsAsync<IOException>(() => fixture.Session.SendAsync(new() { Input = AgentInput.Text("overflow") }).WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.AreEqual(0, executions);
        Assert.AreEqual(0, fixture.Server.Requests("turn/start").Length);
        Assert.IsNull((await fixture.Store.GetStateAsync("session"))!.ProviderSessionId);
        await Assert.ThrowsAsync<IOException>(() => fixture.Server.Client.AccountReadAsync(new()).WaitAsync(TimeSpan.FromSeconds(5)));
    }

    private static JsonObject RootResponse(string id)
    {
        var response = JsonNode.Parse("""
            {"model":"test-model","modelProvider":"openai","cwd":"/workspace","approvalPolicy":"never","approvalsReviewer":"user","sandbox":{"type":"readOnly"},"thread":{"id":"thread","sessionId":"session","cliVersion":"0.162.1","modelProvider":"openai","cwd":"/workspace","createdAt":100,"updatedAt":101,"ephemeral":false,"preview":"","projectId":null,"source":"appServer","status":{"type":"idle"},"turns":[],"canAcceptDirectInput":true}}
            """)!.AsObject();
        response["thread"]!["id"] = id;
        return response;
    }
}
