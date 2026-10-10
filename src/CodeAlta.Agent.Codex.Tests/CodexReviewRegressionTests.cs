using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Agent.Runtime;

namespace CodeAlta.Agent.Codex.Tests;

[TestClass]
public sealed class CodexReviewRegressionTests
{
    [TestMethod]
    public async Task CollisionResolvedToolAliases_SurviveCoreDiscoveryAndInvocation()
    {
        var trimmedCalls = 0;
        var underscoredCalls = 0;
        JsonElement discovered = default;
        JsonElement first = default;
        JsonElement second = default;
        await using var fixture = new BridgeFixture([
            CodexBridgeTests.Tool("_a_b", (_, _) => { trimmedCalls++; return Task.FromResult(CodexBridgeTests.Result("trimmed")); }),
            CodexBridgeTests.Tool("a_b", (_, _) => { underscoredCalls++; return Task.FromResult(CodexBridgeTests.Result("underscored")); }),
        ]);
        fixture.Factory.Configure = server => server.OnTurn = async (fake, _, turn) =>
        {
            discovered = await fake.ToolAsync("discover-aliases", "discover-aliases", turn, "list_tools", new JsonObject { ["prefix"] = "a_b" });
            first = await fake.ToolAsync("trimmed", "trimmed", turn, "call_tool", CodexBridgeTests.Call("a_b"));
            second = await fake.ToolAsync("underscored", "underscored", turn, "call_tool", CodexBridgeTests.Call("a_b_2"));
            await fake.TextTurnAsync(turn, "done");
        };

        await fixture.RunAsync();

        Assert.AreEqual(1, trimmedCalls);
        Assert.AreEqual(1, underscoredCalls);
        using var tools = JsonDocument.Parse(CodexBridgeTests.Output(discovered));
        CollectionAssert.AreEqual(new[] { "a_b", "a_b_2" }, tools.RootElement.EnumerateArray().Select(tool => tool.GetProperty("Name").GetString()).ToArray());
        Assert.AreEqual("trimmed", CodexBridgeTests.Output(first));
        Assert.AreEqual("underscored", CodexBridgeTests.Output(second));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AcknowledgedBinding_MustBeDurableBeforeApprovalEffects(bool failPersistence)
    {
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbacks = 0;
        var paused = false;
        Task<JsonElement>? approval = null;
        await using var factory = new ScriptedCodexFactory
        {
            Configure = server => server.OnTurn = async (fake, _, turn) =>
            {
                approval = fake.RequestHostAsync("checkpoint-approval", "item/commandExecution/requestApproval", Approval(fake.ThreadId, turn));
                await fake.ItemAsync("item/started", turn, ScriptedCodexServer.Command("barrier", "inProgress"));
            },
        };
        await using var executor = new CodexTurnExecutor(factory.CreateOptions());
        executor.AttachRun(new("session", new("run"), (_, _) => { callbacks++; return Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)); }, null));
        var request = CodexTurnExecutorTests.Request([CodexTurnExecutorTests.User("run")]) with
        {
            CommitProviderCheckpoint = async (_, state, _) =>
            {
                if (!paused && state.TryGetProperty("TurnId", out var turn) && turn.ValueKind == JsonValueKind.String)
                {
                    paused = true;
                    blocked.TrySetResult();
                    await release.Task;
                    if (failPersistence) throw new IOException("Acknowledged binding checkpoint failed.");
                }
            },
        };
        var executing = CodexTurnExecutorTests.ExecuteAsync(executor, request);
        await blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        int callbacksBeforeCommit;
        int repliesBeforeCommit;
        try
        {
            await WaitForNativeBarrierAsync(executor);
            callbacksBeforeCommit = Volatile.Read(ref callbacks);
            repliesBeforeCommit = Replies(factory.Connections[0], "checkpoint-approval").Length;
        }
        finally { release.TrySetResult(); }

        if (failPersistence)
        {
            await Assert.ThrowsExactlyAsync<IOException>(() => executing);
            Assert.AreEqual(0, callbacks, "A failed acknowledgement commit cannot prompt the host.");
            Assert.AreEqual(0, Replies(factory.Connections[0], "checkpoint-approval").Length, "A failed acknowledgement commit cannot reply to Codex.");
        }
        else
        {
            await executing;
            Assert.AreEqual("accept", (await approval!).GetProperty("result").GetProperty("decision").GetString());
            Assert.AreEqual(1, callbacks);
        }
        Assert.AreEqual(0, callbacksBeforeCommit, "The acknowledged-binding checkpoint still owns the effect barrier.");
        Assert.AreEqual(0, repliesBeforeCommit);
        await executor.EndRunAsync("session", new("run"));
    }

    [TestMethod]
    public async Task ApprovalAcknowledgementTimeout_CancelsOrFailsItsOwnerWithoutDroppingTheRequest()
    {
        var timeout = TimeSpan.FromMilliseconds(250);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbacks = 0;
        var paused = false;
        Task<JsonElement>? approval = null;
        await using var factory = new ScriptedCodexFactory
        {
            Configure = server => server.OnTurn = async (fake, _, turn) =>
            {
                approval = fake.RequestHostAsync("timed-out-approval", "item/commandExecution/requestApproval", Approval(fake.ThreadId, turn));
                await fake.ItemAsync("item/started", turn, ScriptedCodexServer.Command("barrier", "inProgress"));
            },
        };
        await using var executor = new CodexTurnExecutor(factory.CreateOptions(controlTimeout: timeout));
        executor.AttachRun(new("session", new("run"), (_, _) => { callbacks++; return Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)); }, null));
        var request = CodexTurnExecutorTests.Request([CodexTurnExecutorTests.User("run")]) with
        {
            CommitProviderCheckpoint = async (_, state, _) =>
            {
                if (!paused && state.TryGetProperty("TurnId", out var turn) && turn.ValueKind == JsonValueKind.String)
                {
                    paused = true;
                    blocked.TrySetResult();
                    await release.Task;
                }
            },
        };
        var executing = CodexTurnExecutorTests.ExecuteAsync(executor, request);
        await blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        int callbacksBeforeCommit;
        try
        {
            await WaitForNativeBarrierAsync(executor);
            await Task.Delay(timeout + timeout);
            callbacksBeforeCommit = Volatile.Read(ref callbacks);
            Assert.IsFalse(executing.IsCompleted, "The acknowledged-binding checkpoint is still blocked.");
        }
        finally { release.TrySetResult(); }

        try { await executing; }
        catch (IOException) { }
        catch (System.Threading.Channels.ChannelClosedException) { }
        catch (OperationCanceledException) { }
        var connectionFailed = false;
        try { await factory.Connections[0].Client.AccountReadAsync(new()); }
        catch (IOException) { connectionFailed = true; }
        if (!connectionFailed)
        {
            try { await approval!.WaitAsync(timeout + TimeSpan.FromMilliseconds(100)); }
            catch (TimeoutException) { }
        }
        var canceled = Replies(factory.Connections[0], "timed-out-approval").Any(frame => frame.TryGetProperty("result", out var result) && result.GetProperty("decision").GetString() == "cancel");

        Assert.AreEqual(0, callbacksBeforeCommit);
        Assert.IsTrue(connectionFailed || canceled, "The approval was silently consumed: the owner connection remains usable and Codex received no cancellation.");
        Assert.AreEqual(0, callbacks);
        await executor.EndRunAsync("session", new("run"));
    }

    [TestMethod]
    public async Task CanceledApproval_WaitingBehindWriterAdmitsNoAffirmativeFrame()
    {
        var callbacks = 0;
        using var run = new CancellationTokenSource();
        await using var factory = new ScriptedCodexFactory
        {
            Configure = server => server.OnTurn = (fake, _, turn) => fake.ItemAsync("item/started", turn, ScriptedCodexServer.Command("initial", "inProgress")),
        };
        await using var executor = new CodexTurnExecutor(factory.CreateOptions());
        executor.AttachRun(new("session", new("run"), (_, _) => { callbacks++; return Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)); }, null) { ExecutionToken = run.Token });
        await CodexTurnExecutorTests.ExecuteAsync(executor, CodexTurnExecutorTests.Request([CodexTurnExecutorTests.User("run")]));
        var server = factory.Connections[0];
        var block = server.BlockNextClientWrite("account/read");
        var blocker = server.Client.AccountReadAsync(new());
        await block.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var reply = server.RequestHostAsync("blocked-approval", "item/commandExecution/requestApproval", Approval(server.ThreadId, "turn-1"));
        try
        {
            await server.ItemAsync("item/started", "turn-1", ScriptedCodexServer.Command("barrier", "inProgress"));
            await WaitForNativeBarrierAsync(executor);
            Assert.AreEqual(1, callbacks);
            Assert.AreEqual(0, Replies(server, "blocked-approval").Length);
            await run.CancelAsync();
        }
        finally { block.Release.TrySetResult(); }
        try { await blocker; }
        catch (IOException) { }
        await ObserveReplyAsync(reply);

        Assert.IsFalse(Replies(server, "blocked-approval").Any(frame => frame.TryGetProperty("result", out var result) && result.GetProperty("decision").GetString() is "accept" or "acceptForSession"));
        await executor.EndRunAsync("session", new("run"));
    }

    [TestMethod]
    public async Task CanceledBridgeReplies_WaitingBehindWriterAdmitNoPositiveFrame()
    {
        await using var fixture = new BridgeFailureFixture();
        var call = await fixture.StartAsync();
        await fixture.Executor.BeforeToolAsync("session", call, CancellationToken.None);
        var result = await fixture.ResolveAsync(call);
        var block = fixture.Server.BlockNextClientWrite("account/read");
        var blocker = fixture.Server.Client.AccountReadAsync(new());
        await block.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var duplicate = fixture.Server.ToolAsync("duplicate-behind-writer", "call", "turn-1", "call_tool", CodexBridgeTests.Call("count"));
        Task committing;
        try
        {
            await fixture.Server.ItemAsync("item/started", "turn-1", ScriptedCodexServer.Command("barrier", "inProgress"));
            await WaitForNativeBarrierAsync(fixture.Executor);
            committing = fixture.Executor.AfterToolAsync("session", call, result, CancellationToken.None).AsTask();
            Assert.IsTrue(fixture.Committed!.Value.GetProperty("Invocations")[0].TryGetProperty("Result", out _));
            Assert.IsFalse(committing.IsCompleted);
            await fixture.RunLifetime.CancelAsync();
        }
        finally { block.Release.TrySetResult(); }
        try { await blocker; }
        catch (IOException) { }
        try { await committing; }
        catch (OperationCanceledException) { }
        catch (InvalidOperationException) { }
        catch (IOException) { }
        await ObserveReplyAsync(duplicate);

        Assert.AreEqual(1, fixture.Executions);
        Assert.IsFalse(Replies(fixture.Server, "duplicate-behind-writer").Concat(Replies(fixture.Server, "bridge")).Any(frame => frame.TryGetProperty("result", out var observed) && observed.GetProperty("success").GetBoolean()));
    }

    [TestMethod]
    [DataRow("9007199254740993", null, true)]
    [DataRow("1.0000000000000001", null, false)]
    [DataRow("9007199254740993", "9007199254740992", false)]
    [DataRow("9007199254740993", "9007199254740993", true)]
    public async Task McpIntegerAnswers_PreserveExactValueAndBounds(string answer, string? maximum, bool accepted)
    {
        JsonElement reply = default;
        await using var fixture = new BridgeFixture([]);
        fixture.Input = (_, _) => Task.FromResult(new AgentUserInputResponse(new Dictionary<string, string> { ["integer"] = answer }));
        fixture.Factory.Configure = server => server.OnTurn = async (fake, _, turn) =>
        {
            var scalar = new JsonObject { ["type"] = "integer" };
            if (maximum is not null) scalar["maximum"] = JsonNode.Parse(maximum);
            reply = await fake.RequestHostAsync("exact-integer", "mcpServer/elicitation/request", new JsonObject
            {
                ["threadId"] = fake.ThreadId, ["turnId"] = turn, ["serverName"] = "test", ["mode"] = "form", ["message"] = "Integer",
                ["requestedSchema"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["integer"] = scalar }, ["required"] = new JsonArray("integer") },
            });
            await fake.TextTurnAsync(turn, "done");
        };

        await fixture.RunAsync();

        Assert.AreEqual(accepted ? "accept" : "cancel", reply.GetProperty("result").GetProperty("action").GetString());
        if (accepted) Assert.AreEqual(answer, reply.GetProperty("result").GetProperty("content").GetProperty("integer").GetRawText());
    }

    [TestMethod]
    public async Task QuestionWithoutChoicesOrFreeform_CancelsBeforeHostPrompt()
    {
        var callbacks = 0;
        JsonElement reply = default;
        await using var fixture = new BridgeFixture([]);
        fixture.Input = (_, _) => { callbacks++; return Task.FromResult(new AgentUserInputResponse(new Dictionary<string, string> { ["unanswerable"] = "arbitrary" })); };
        fixture.Factory.Configure = server => server.OnTurn = async (fake, _, turn) =>
        {
            reply = await fake.RequestHostAsync("unanswerable", "item/tool/requestUserInput", new JsonObject
            {
                ["threadId"] = fake.ThreadId, ["turnId"] = turn, ["itemId"] = "unanswerable", ["isBlocking"] = true,
                ["questions"] = JsonNode.Parse("""[{"id":"unanswerable","header":"Question","question":"Choose","isOther":false}]"""),
            });
            await fake.TextTurnAsync(turn, "done");
        };

        await fixture.RunAsync();

        Assert.AreEqual(0, callbacks);
        Assert.AreEqual(0, reply.GetProperty("result").GetProperty("answers").EnumerateObject().Count());
    }

    [TestMethod]
    [DataRow("{\"type\":\"string\",\"minLength\":-1}")]
    [DataRow("{\"type\":\"string\",\"minLength\":1.5}")]
    [DataRow("{\"type\":\"string\",\"minLength\":\"1\"}")]
    [DataRow("{\"type\":\"integer\",\"minimum\":2,\"maximum\":1}")]
    public async Task InvalidScalarConstraints_CancelBeforeHostPrompt(string scalar)
    {
        var callbacks = 0;
        JsonElement reply = default;
        await using var fixture = new BridgeFixture([]);
        fixture.Input = (_, _) => { callbacks++; return Task.FromResult(new AgentUserInputResponse(new Dictionary<string, string> { ["field"] = "2" })); };
        fixture.Factory.Configure = server => server.OnTurn = async (fake, _, turn) =>
        {
            reply = await fake.RequestHostAsync("invalid-scalar", "mcpServer/elicitation/request", new JsonObject
            {
                ["threadId"] = fake.ThreadId, ["turnId"] = turn, ["serverName"] = "test", ["mode"] = "form", ["message"] = "Invalid constraints",
                ["requestedSchema"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["field"] = JsonNode.Parse(scalar) }, ["required"] = new JsonArray("field") },
            });
            await fake.TextTurnAsync(turn, "done");
        };

        await fixture.RunAsync();

        Assert.AreEqual(0, callbacks);
        Assert.IsTrue(reply.TryGetProperty("error", out _) || reply.GetProperty("result").GetProperty("action").GetString() == "cancel");
    }

    [TestMethod]
    public async Task PermissionCallback_CannotMutateTheGrantedNativeProfile()
    {
        JsonElement reply = default;
        await using var fixture = new BridgeFixture([]);
        fixture.Permission = (request, _) =>
        {
            var permission = (AgentAdditionalPermissionRequest)request;
            if (permission.ReadPaths is IList<string> paths)
            {
                try { paths[0] = "/unexpected/read"; }
                catch (NotSupportedException) { }
            }
            return Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce));
        };
        fixture.Factory.Configure = server => server.OnTurn = async (fake, _, turn) =>
        {
            var request = Approval(fake.ThreadId, turn);
            request["permissions"] = JsonNode.Parse("""{"fileSystem":{"read":["/requested/read"]}}""");
            reply = await fake.RequestHostAsync("immutable-permission", "item/permissions/requestApproval", request);
            await fake.TextTurnAsync(turn, "done");
        };

        await fixture.RunAsync();

        Assert.AreEqual("/requested/read", reply.GetProperty("result").GetProperty("permissions").GetProperty("fileSystem").GetProperty("read")[0].GetString());
    }

    private static JsonObject Approval(string thread, string turn) => new()
    {
        ["threadId"] = thread, ["turnId"] = turn, ["itemId"] = "approval", ["startedAtMs"] = 100L, ["command"] = "test", ["cwd"] = "/workspace",
    };
    private static JsonElement[] Replies(ScriptedCodexServer server, string id)
        => server.Frames.Where(frame => !frame.TryGetProperty("method", out _) && frame.GetProperty("id").ValueKind == JsonValueKind.String && frame.GetProperty("id").GetString() == id).ToArray();
    private static async Task WaitForNativeBarrierAsync(CodexTurnExecutor executor)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        var call = new AgentMessagePart.ToolCall("codex:thread-1:turn-1:barrier", "codex_native", JsonDocument.Parse("{}").RootElement.Clone());
        while (true)
        {
            try { executor.ResolveTool("session", call, null); return; }
            catch (InvalidOperationException) when (DateTime.UtcNow < deadline) { await Task.Yield(); }
        }
    }
    private static async Task ObserveReplyAsync(Task<JsonElement> reply)
    {
        try { await reply.WaitAsync(TimeSpan.FromSeconds(1)); }
        catch (TimeoutException) { }
        catch (OperationCanceledException) { }
    }
}
