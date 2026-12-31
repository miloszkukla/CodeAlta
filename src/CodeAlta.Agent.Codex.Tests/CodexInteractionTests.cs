using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Agent.Runtime;

namespace CodeAlta.Agent.Codex.Tests;

[TestClass]
public sealed class CodexInteractionTests
{
    [TestMethod]
    [DataRow("item/commandExecution/requestApproval", AgentPermissionDecisionKind.AllowOnce, "accept")]
    [DataRow("item/commandExecution/requestApproval", AgentPermissionDecisionKind.AllowForSession, "acceptForSession")]
    [DataRow("item/commandExecution/requestApproval", AgentPermissionDecisionKind.Deny, "decline")]
    [DataRow("item/commandExecution/requestApproval", AgentPermissionDecisionKind.Cancel, "cancel")]
    [DataRow("item/fileChange/requestApproval", AgentPermissionDecisionKind.AllowOnce, "accept")]
    [DataRow("item/fileChange/requestApproval", AgentPermissionDecisionKind.AllowForSession, "acceptForSession")]
    [DataRow("item/fileChange/requestApproval", AgentPermissionDecisionKind.Deny, "decline")]
    [DataRow("item/fileChange/requestApproval", AgentPermissionDecisionKind.Cancel, "cancel")]
    public async Task NativeApprovals_MapOwnedTypedDecisions(string method, AgentPermissionDecisionKind decision, string native)
    {
        AgentPermissionRequest? prompt = null;
        await using var fixture = new BridgeFixture([]);
        fixture.Permission = (request, _) => { prompt = request; return Task.FromResult(new AgentPermissionDecision(decision)); };

        var reply = await RunInteractionAsync(fixture, method, (thread, turn) => Approval(thread, turn));

        Assert.AreEqual(native, reply.GetProperty("result").GetProperty("decision").GetString());
        Assert.IsNotNull(prompt);
        Assert.IsTrue(prompt.RequiresUserDecision);
        Assert.AreEqual(fixture.Session!.SessionId, prompt.SessionId);
        Assert.IsNotNull(prompt.RunId);
        StringAssert.Contains(prompt.InteractionId, "codex:thread-1:turn-1:item");
        if (method.Contains("commandExecution", StringComparison.Ordinal))
        {
            Assert.IsInstanceOfType<AgentCommandPermissionRequest>(prompt);
            Assert.AreEqual("echo test", ((AgentCommandPermissionRequest)prompt).Command);
        }
        else
        {
            Assert.IsInstanceOfType<AgentFileChangePermissionRequest>(prompt);
            Assert.AreEqual("/workspace/grant", ((AgentFileChangePermissionRequest)prompt).GrantRoot);
        }
    }

    [TestMethod]
    [DataRow("command", "Run a command")]
    [DataRow("writeStdin", "Send input to a running terminal")]
    [DataRow("humanCommand", "Run a user command")]
    public async Task CommandApproval_PresentsActionAndEnvironmentWithOriginalReason(string kind, string action)
    {
        AgentPermissionRequest? prompt = null;
        await using var fixture = new BridgeFixture([]);
        fixture.Permission = (request, _) => { prompt = request; return Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)); };
        var reply = await RunInteractionAsync(fixture, "item/commandExecution/requestApproval", (thread, turn) =>
        {
            var request = Approval(thread, turn);
            request["kind"] = kind;
            request["environmentId"] = "remote-linux";
            return request;
        });

        Assert.AreEqual("accept", reply.GetProperty("result").GetProperty("decision").GetString());
        var command = Assert.IsInstanceOfType<AgentCommandPermissionRequest>(prompt);
        Assert.IsTrue(command.RequiresUserDecision);
        Assert.AreEqual("echo test", command.Command);
        Assert.AreEqual("/workspace", command.WorkingDirectory);
        Assert.AreEqual($"{action} in Codex environment \"remote-linux\". Test approval", command.Reason);
    }

    [TestMethod]
    public async Task UnknownCommandApprovalKind_CancelsWithoutPrompting()
    {
        var prompts = 0;
        await using var fixture = new BridgeFixture([]);
        fixture.Permission = (_, _) => { prompts++; return Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)); };
        var reply = await RunInteractionAsync(fixture, "item/commandExecution/requestApproval", (thread, turn) =>
        {
            var request = Approval(thread, turn);
            request["kind"] = "futureAction";
            return request;
        });

        Assert.AreEqual("cancel", reply.GetProperty("result").GetProperty("decision").GetString());
        Assert.AreEqual(0, prompts);
    }

    [TestMethod]
    public async Task UnavailableCommandDecision_CancelsTheNativeRequest()
    {
        await using var fixture = new BridgeFixture([]);
        var reply = await RunInteractionAsync(fixture, "item/commandExecution/requestApproval", (thread, turn) =>
        {
            var request = Approval(thread, turn);
            request["availableDecisions"] = new JsonArray("decline", "cancel");
            return request;
        });

        Assert.AreEqual("cancel", reply.GetProperty("result").GetProperty("decision").GetString());
    }

    [TestMethod]
    [DataRow("exec", AgentPermissionDecisionKind.AllowOnce, "accept")]
    [DataRow("exec", AgentPermissionDecisionKind.AllowForSession, "acceptForSession")]
    [DataRow("exec", AgentPermissionDecisionKind.Deny, "decline")]
    [DataRow("exec", AgentPermissionDecisionKind.Cancel, "cancel")]
    [DataRow("network", AgentPermissionDecisionKind.AllowOnce, "accept")]
    [DataRow("network", AgentPermissionDecisionKind.AllowForSession, "acceptForSession")]
    [DataRow("network", AgentPermissionDecisionKind.Deny, "decline")]
    [DataRow("network", AgentPermissionDecisionKind.Cancel, "cancel")]
    [DataRow("both", AgentPermissionDecisionKind.AllowOnce, "accept")]
    public async Task OptionalPolicyProposals_PreserveOwnedPlainDecisionsWithoutApplyingAmendments(string proposal, AgentPermissionDecisionKind decision, string expected)
    {
        var callbacks = 0;
        await using var fixture = new BridgeFixture([]);
        fixture.Permission = (request, _) =>
        {
            Interlocked.Increment(ref callbacks);
            Assert.IsInstanceOfType<AgentCommandPermissionRequest>(request);
            Assert.AreEqual(fixture.Session!.SessionId, request.SessionId);
            Assert.IsNotNull(request.RunId);
            Assert.AreEqual("echo test", ((AgentCommandPermissionRequest)request).Command);
            return Task.FromResult(new AgentPermissionDecision(decision));
        };

        var reply = await RunInteractionAsync(fixture, "item/commandExecution/requestApproval", (thread, turn) =>
        {
            var request = Approval(thread, turn);
            AddPolicyProposals(request, proposal);
            request["availableDecisions"] = new JsonArray("accept", "acceptForSession", "decline", "cancel", ExecAmendmentDecision(), NetworkAmendmentDecision());
            return request;
        });

        Assert.AreEqual(1, callbacks, "An optional persistence proposal cannot suppress an available plain command decision.");
        var result = reply.GetProperty("result");
        Assert.AreEqual(1, result.EnumerateObject().Count());
        Assert.AreEqual(JsonValueKind.String, result.GetProperty("decision").ValueKind, "A plain host decision must never authorize a native policy amendment.");
        Assert.AreEqual(expected, result.GetProperty("decision").GetString());
    }

    [TestMethod]
    [DataRow("exec")]
    [DataRow("network")]
    public async Task ProposalOnlyCommandDecisions_CancelBeforeHostPrompting(string proposal)
    {
        var callbacks = 0;
        await using var fixture = new BridgeFixture([]);
        fixture.Permission = (_, _) => { Interlocked.Increment(ref callbacks); return Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)); };

        var reply = await RunInteractionAsync(fixture, "item/commandExecution/requestApproval", (thread, turn) =>
        {
            var request = Approval(thread, turn);
            AddPolicyProposals(request, proposal);
            request["availableDecisions"] = new JsonArray(proposal == "exec" ? ExecAmendmentDecision() : NetworkAmendmentDecision(), JsonValue.Create("cancel"));
            return request;
        });

        Assert.AreEqual(0, callbacks);
        Assert.AreEqual("cancel", reply.GetProperty("result").GetProperty("decision").GetString());
    }

    [TestMethod]
    public async Task OptionalPolicyProposal_UnavailableHostDecisionStillCancelsWithoutAnAmendment()
    {
        var callbacks = 0;
        await using var fixture = new BridgeFixture([]);
        fixture.Permission = (_, _) => { Interlocked.Increment(ref callbacks); return Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowForSession)); };

        var reply = await RunInteractionAsync(fixture, "item/commandExecution/requestApproval", (thread, turn) =>
        {
            var request = Approval(thread, turn);
            AddPolicyProposals(request, "exec");
            request["availableDecisions"] = new JsonArray("accept", "decline", "cancel", ExecAmendmentDecision());
            return request;
        });

        Assert.AreEqual(1, callbacks);
        Assert.AreEqual(JsonValueKind.String, reply.GetProperty("result").GetProperty("decision").ValueKind);
        Assert.AreEqual("cancel", reply.GetProperty("result").GetProperty("decision").GetString());
    }

    [TestMethod]
    [DataRow("command", null)]
    [DataRow("command", "")]
    [DataRow("command", " ")]
    [DataRow("cwd", null)]
    [DataRow("cwd", "")]
    [DataRow("cwd", " ")]
    public async Task MissingCommandApprovalDetails_CancelBeforeHostPrompting(string field, string? value)
    {
        var callbacks = 0;
        await using var fixture = new BridgeFixture([]);
        fixture.Permission = (_, _) => { Interlocked.Increment(ref callbacks); return Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)); };

        var reply = await RunInteractionAsync(fixture, "item/commandExecution/requestApproval", (thread, turn) =>
        {
            var request = Approval(thread, turn);
            if (value is null) request.Remove(field);
            else request[field] = value;
            request["availableDecisions"] = new JsonArray("accept", "decline", "cancel");
            return request;
        });

        Assert.AreEqual(0, callbacks, "Incomplete native command approval details must not borrow the session workspace or prompt the host.");
        Assert.AreEqual("cancel", reply.GetProperty("result").GetProperty("decision").GetString());
    }

    [TestMethod]
    [DataRow("additionalPermissions")]
    [DataRow("networkApprovalContext")]
    public async Task UnsupportedCommandApprovalContexts_CancelBeforeHostPrompting(string field)
    {
        var callbacks = 0;
        await using var fixture = new BridgeFixture([]);
        fixture.Permission = (_, _) => { Interlocked.Increment(ref callbacks); return Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)); };

        var reply = await RunInteractionAsync(fixture, "item/commandExecution/requestApproval", (thread, turn) =>
        {
            var request = Approval(thread, turn);
            request[field] = JsonNode.Parse(field == "additionalPermissions"
                ? """{"network":{"enabled":true}}"""
                : """{"host":"example.invalid","protocol":"https"}""");
            request["availableDecisions"] = new JsonArray("accept", "decline", "cancel");
            return request;
        });

        Assert.AreEqual(0, callbacks);
        Assert.AreEqual("cancel", reply.GetProperty("result").GetProperty("decision").GetString());
    }

    [TestMethod]
    [DataRow("empty")]
    [DataRow("unknown")]
    [DataRow("decline-only")]
    public async Task CommandApprovalWithoutPlainAcceptance_CancelsBeforeHostPrompting(string choices)
    {
        var callbacks = 0;
        await using var fixture = new BridgeFixture([]);
        fixture.Permission = (_, _) => { Interlocked.Increment(ref callbacks); return Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)); };

        var reply = await RunInteractionAsync(fixture, "item/commandExecution/requestApproval", (thread, turn) =>
        {
            var request = Approval(thread, turn);
            request["availableDecisions"] = choices switch
            {
                "empty" => new JsonArray(),
                "unknown" => new JsonArray("unknown", "cancel"),
                _ => new JsonArray("decline", "cancel"),
            };
            return request;
        });

        Assert.AreEqual(0, callbacks);
        Assert.AreEqual("cancel", reply.GetProperty("result").GetProperty("decision").GetString());
    }

    [TestMethod]
    [DataRow("foreign-thread", "turn-1")]
    [DataRow("thread-1", "foreign-turn")]
    public async Task UnownedInteraction_DoesNotInvokeTheHost(string thread, string turn)
    {
        var prompts = 0;
        await using var fixture = new BridgeFixture([]);
        fixture.Permission = (_, _) => { prompts++; return Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)); };

        var reply = await RunInteractionAsync(fixture, "item/commandExecution/requestApproval", (_, _) => Approval(thread, turn));

        Assert.AreEqual(0, prompts);
        Assert.AreEqual("cancel", reply.GetProperty("result").GetProperty("decision").GetString());
    }

    [TestMethod]
    [DataRow(AgentPermissionDecisionKind.AllowOnce, "turn")]
    [DataRow(AgentPermissionDecisionKind.AllowForSession, "session")]
    [DataRow(AgentPermissionDecisionKind.Deny, "turn")]
    [DataRow(AgentPermissionDecisionKind.Cancel, "turn")]
    public async Task AdditionalPermissions_GrantExactlyTheApprovedProfile(AgentPermissionDecisionKind decision, string scope)
    {
        AgentAdditionalPermissionRequest? prompt = null;
        await using var fixture = new BridgeFixture([]);
        fixture.Permission = (request, _) => { prompt = (AgentAdditionalPermissionRequest)request; return Task.FromResult(new AgentPermissionDecision(decision)); };

        var reply = await RunInteractionAsync(fixture, "item/permissions/requestApproval", (thread, turn) =>
        {
            var request = Approval(thread, turn);
            request["permissions"] = JsonNode.Parse("""{"fileSystem":{"read":["/workspace/read"],"write":["/workspace/write"]},"network":{"enabled":true}}""");
            return request;
        });

        Assert.IsNotNull(prompt);
        Assert.IsTrue(prompt.RequiresUserDecision);
        CollectionAssert.AreEqual(new[] { "/workspace/read" }, prompt.ReadPaths.ToArray());
        CollectionAssert.AreEqual(new[] { "/workspace/write" }, prompt.WritePaths.ToArray());
        Assert.IsTrue(prompt.Network);
        var result = reply.GetProperty("result");
        if (decision is AgentPermissionDecisionKind.AllowOnce or AgentPermissionDecisionKind.AllowForSession)
        {
            Assert.AreEqual(scope, result.GetProperty("scope").GetString());
            Assert.AreEqual("/workspace/read", result.GetProperty("permissions").GetProperty("fileSystem").GetProperty("read")[0].GetString());
            Assert.AreEqual("/workspace/write", result.GetProperty("permissions").GetProperty("fileSystem").GetProperty("write")[0].GetString());
            Assert.IsTrue(result.GetProperty("permissions").GetProperty("network").GetProperty("enabled").GetBoolean());
        }
        else Assert.AreEqual(0, result.GetProperty("permissions").EnumerateObject().Count());
    }

    [TestMethod]
    [DataRow("relative-path")]
    [DataRow("granular-entry")]
    public async Task UnsupportedPermissionProfiles_CancelBeforePrompting(string form)
    {
        var prompts = 0;
        await using var fixture = new BridgeFixture([]);
        fixture.Permission = (_, _) => { prompts++; return Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)); };
        var reply = await RunInteractionAsync(fixture, "item/permissions/requestApproval", (thread, turn) =>
        {
            var request = Approval(thread, turn);
            request["permissions"] = JsonNode.Parse(form == "relative-path"
                ? """{"fileSystem":{"read":["relative"]}}"""
                : """{"fileSystem":{"entries":[{"access":"write","path":{"type":"path","path":"/workspace/write"}}]}}""");
            return request;
        });

        Assert.AreEqual(0, prompts);
        Assert.AreEqual(0, reply.GetProperty("result").GetProperty("permissions").EnumerateObject().Count());
    }

    [TestMethod]
    public async Task NativeQuestion_PreservesChoicesSecretsAndAnswerIdentity()
    {
        AgentUserInputRequest? prompt = null;
        await using var fixture = new BridgeFixture([]);
        fixture.Input = (request, _) => { prompt = request; return Task.FromResult(new AgentUserInputResponse(new Dictionary<string, string> { ["choice"] = "one", ["secret"] = "private value" })); };

        var reply = await RunInteractionAsync(fixture, "item/tool/requestUserInput", (thread, turn) => Questions(thread, turn,
            """[{"id":"choice","header":"Choose","question":"Pick one","isOther":false,"options":[{"label":"one","description":"First"},{"label":"two","description":"Second"}]},{"id":"secret","header":"Secret","question":"Enter value","isSecret":true}]"""));

        Assert.IsNotNull(prompt);
        Assert.AreEqual(fixture.Session!.SessionId, prompt.SessionId);
        Assert.AreEqual(2, prompt.Form.Prompts.Count);
        Assert.IsFalse(prompt.Form.Prompts[0].AllowFreeform);
        Assert.AreEqual("First", prompt.Form.Prompts[0].Options![0].Description);
        Assert.IsTrue(prompt.Form.Prompts[1].IsSecret);
        Assert.AreEqual("one", reply.GetProperty("result").GetProperty("answers").GetProperty("choice").GetProperty("answers")[0].GetString());
        Assert.AreEqual("private value", reply.GetProperty("result").GetProperty("answers").GetProperty("secret").GetProperty("answers")[0].GetString());
    }

    [TestMethod]
    [DataRow("bad-answer")]
    [DataRow("missing-answer")]
    [DataRow("canceled")]
    [DataRow("duplicate-id")]
    [DataRow("extra-answer")]
    public async Task InvalidOrCanceledQuestions_ReturnNoAnswers(string mode)
    {
        var prompts = 0;
        await using var fixture = new BridgeFixture([]);
        fixture.Input = (_, _) =>
        {
            prompts++;
            if (mode == "canceled") throw new OperationCanceledException();
            return Task.FromResult(new AgentUserInputResponse(mode == "missing-answer" ? new Dictionary<string, string>() : mode == "extra-answer"
                ? new Dictionary<string, string> { ["choice"] = "one", ["extra"] = "unrequested" }
                : new Dictionary<string, string> { ["choice"] = "invalid" }));
        };
        var question = """{"id":"choice","header":"Choose","question":"Pick one","isOther":false,"options":[{"label":"one","description":"First"}]}""";

        var reply = await RunInteractionAsync(fixture, "item/tool/requestUserInput", (thread, turn) => Questions(thread, turn, "[" + question + (mode == "duplicate-id" ? "," + question : "") + "]"));

        Assert.AreEqual(mode == "duplicate-id" ? 0 : 1, prompts);
        Assert.AreEqual(0, reply.GetProperty("result").GetProperty("answers").EnumerateObject().Count());
    }

    [TestMethod]
    public async Task McpForm_ValidatesTypedAnswersAndReturnsNativeContent()
    {
        AgentUserInputRequest? prompt = null;
        await using var fixture = new BridgeFixture([]);
        fixture.Input = (request, _) =>
        {
            prompt = request;
            return Task.FromResult(new AgentUserInputResponse(new Dictionary<string, string> { ["name"] = "Ada", ["mode"] = "fast", ["enabled"] = "true", ["count"] = "2" }));
        };
        var reply = await RunInteractionAsync(fixture, "mcpServer/elicitation/request", (thread, turn) => Elicitation(thread, turn,
            """{"type":"object","properties":{"name":{"type":"string","minLength":1},"mode":{"type":"string","enum":["fast","slow"]},"enabled":{"type":"boolean"},"count":{"type":"integer","minimum":1,"maximum":3}},"required":["name","mode","enabled","count"]}"""));

        Assert.IsNotNull(prompt);
        Assert.AreEqual(4, prompt.Form.Prompts.Count);
        StringAssert.Contains(prompt.Form.Prompts[0].Question, "test-server");
        StringAssert.Contains(prompt.Form.Prompts[0].Question, "Test form");
        Assert.AreEqual("accept", reply.GetProperty("result").GetProperty("action").GetString());
        var content = reply.GetProperty("result").GetProperty("content");
        Assert.AreEqual("Ada", content.GetProperty("name").GetString());
        Assert.AreEqual("fast", content.GetProperty("mode").GetString());
        Assert.IsTrue(content.GetProperty("enabled").GetBoolean());
        Assert.AreEqual(2, content.GetProperty("count").GetInt32());
    }

    [TestMethod]
    [DataRow("url")]
    [DataRow("openai/form")]
    [DataRow("openai/userVerification")]
    [DataRow("unsupported-schema")]
    [DataRow("bad-answer")]
    [DataRow("canceled")]
    [DataRow("out-of-bounds")]
    [DataRow("extra-answer")]
    [DataRow("missing-answer")]
    public async Task UnsupportedOrInvalidMcpForms_ExplicitlyCancel(string mode)
    {
        var prompts = 0;
        await using var fixture = new BridgeFixture([]);
        fixture.Input = (_, _) =>
        {
            prompts++;
            if (mode == "canceled") throw new OperationCanceledException();
            return Task.FromResult(new AgentUserInputResponse(mode == "missing-answer" ? new Dictionary<string, string>() : mode == "extra-answer"
                ? new Dictionary<string, string> { ["count"] = "1", ["extra"] = "unrequested" }
                : new Dictionary<string, string> { ["count"] = mode == "out-of-bounds" ? "9" : "not a number" }));
        };
        var reply = await RunInteractionAsync(fixture, "mcpServer/elicitation/request", (thread, turn) =>
        {
            if (mode == "url") return new() { ["threadId"] = thread, ["turnId"] = turn, ["serverName"] = "test", ["mode"] = "url", ["elicitationId"] = "link", ["message"] = "Visit link", ["url"] = "https://example.invalid" };
            if (mode == "openai/form") return new() { ["threadId"] = thread, ["turnId"] = turn, ["serverName"] = "test", ["mode"] = "openai/form", ["message"] = "Specialized", ["requestedSchema"] = new JsonObject { ["type"] = "object" } };
            if (mode == "openai/userVerification") return new() { ["threadId"] = thread, ["turnId"] = turn, ["serverName"] = "test", ["mode"] = mode, ["challenge"] = "proof", ["title"] = "Verify", ["description"] = "Confirm identity" };
            return Elicitation(thread, turn, mode == "unsupported-schema"
                ? """{"type":"object","properties":{"nested":{"type":"object","properties":{}}},"required":["nested"]}"""
                : """{"type":"object","properties":{"count":{"type":"integer","maximum":3}},"required":["count"]}""");
        });

        Assert.AreEqual(mode is "url" or "openai/form" or "openai/userVerification" or "unsupported-schema" ? 0 : 1, prompts);
        Assert.AreEqual("cancel", reply.GetProperty("result").GetProperty("action").GetString());
    }

    [TestMethod]
    public async Task PendingInteraction_DoesNotBlockNativeCommandProgress()
    {
        var ask = new TaskCompletionSource<AgentUserInputResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<JsonElement>? reply = null;
        await using var factory = new ScriptedCodexFactory
        {
            Configure = server => server.OnTurn = async (fake, _, turn) =>
            {
                reply = fake.RequestHostAsync("blocked-question", "item/tool/requestUserInput", Questions(fake.ThreadId, turn, """[{"id":"question","header":"Ask","question":"Continue?"}]"""));
                await fake.ItemAsync("item/started", turn, ScriptedCodexServer.Command("running", "inProgress"));
            },
        };
        await using var executor = new CodexTurnExecutor(factory.CreateOptions());
        executor.AttachRun(new("session", new("run"), static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
            (_, _) => { entered.TrySetResult(); return ask.Task; }));
        var segment = await CodexTurnExecutorTests.ExecuteAsync(executor, CodexTurnExecutorTests.Request([CodexTurnExecutorTests.User("run")]));
        await entered.Task.WithinAsync(TestTime.Seconds(5));
        var call = segment.AssistantMessage.Parts.OfType<AgentMessagePart.ToolCall>().Single();
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = executor.ResolveTool("session", call, null)!.Handler(new(new("codex-server"), "session", call.CallId, call.Name, call.Arguments,
            (update, _) => { received.TrySetResult(update.Delta); return ValueTask.CompletedTask; }), CancellationToken.None);

        await factory.Connections[0].NotifyAsync("item/commandExecution/outputDelta", new JsonObject { ["threadId"] = "thread-1", ["turnId"] = "turn-1", ["itemId"] = "running", ["delta"] = "while question waits" });

        Assert.AreEqual("while question waits", await received.Task.WithinAsync(TestTime.Seconds(5)));
        Assert.IsFalse(ask.Task.IsCompleted);
        Assert.IsFalse(pending.IsCompleted);
        ask.SetResult(new(new Dictionary<string, string> { ["question"] = "yes" }));
        Assert.AreEqual("yes", (await reply!).GetProperty("result").GetProperty("answers").GetProperty("question").GetProperty("answers")[0].GetString());
        await factory.Connections[0].ItemAsync("item/completed", "turn-1", ScriptedCodexServer.Command("running", "completed", "done"));
        Assert.IsTrue((await pending.WithinAsync(TestTime.Seconds(5))).Success);
        await executor.EndRunAsync("session", new("run"));
    }

    [TestMethod]
    public async Task CanceledRun_RejectsLateHostApproval()
    {
        var approval = new TaskCompletionSource<AgentPermissionDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<JsonElement>? reply = null;
        using var lifetime = new CancellationTokenSource();
        await using var factory = new ScriptedCodexFactory
        {
            Configure = server => server.OnTurn = async (fake, _, turn) =>
            {
                reply = fake.RequestHostAsync("late", "item/commandExecution/requestApproval", Approval(fake.ThreadId, turn));
                await fake.ItemAsync("item/started", turn, ScriptedCodexServer.Command("running", "inProgress"));
            },
        };
        await using var executor = new CodexTurnExecutor(factory.CreateOptions());
        executor.AttachRun(new("session", new("run"), (_, _) => { entered.TrySetResult(); return approval.Task; }, null) { ExecutionToken = lifetime.Token });
        await CodexTurnExecutorTests.ExecuteAsync(executor, CodexTurnExecutorTests.Request([CodexTurnExecutorTests.User("run")]));
        await entered.Task.WithinAsync(TestTime.Seconds(5));

        await lifetime.CancelAsync();
        approval.SetResult(new(AgentPermissionDecisionKind.AllowForSession));

        Assert.AreEqual("cancel", (await reply!).GetProperty("result").GetProperty("decision").GetString());
        await executor.EndRunAsync("session", new("run"));
    }

    private static async Task<JsonElement> RunInteractionAsync(BridgeFixture fixture, string method, Func<string, string, JsonObject> parameters)
    {
        JsonElement reply = default;
        fixture.Factory.Configure = server => server.OnTurn = async (fake, _, turn) =>
        {
            reply = await fake.RequestHostAsync("interaction", method, parameters(fake.ThreadId, turn));
            await fake.TextTurnAsync(turn, "done");
        };
        await fixture.RunAsync();
        return reply;
    }
    private static JsonObject Approval(string thread, string turn) => new()
    {
        ["threadId"] = thread, ["turnId"] = turn, ["itemId"] = "item", ["startedAtMs"] = 100L,
        ["command"] = "echo test", ["cwd"] = "/workspace", ["grantRoot"] = "/workspace/grant", ["reason"] = "Test approval",
    };
    private static void AddPolicyProposals(JsonObject request, string proposal)
    {
        if (proposal is "exec" or "both") request["proposedExecpolicyAmendment"] = new JsonArray("echo");
        if (proposal is "network" or "both") request["proposedNetworkPolicyAmendments"] = new JsonArray(new JsonObject { ["host"] = "example.invalid", ["action"] = "allow" });
    }
    private static JsonObject ExecAmendmentDecision() => new() { ["acceptWithExecpolicyAmendment"] = new JsonObject { ["execpolicy_amendment"] = new JsonArray("echo") } };
    private static JsonObject NetworkAmendmentDecision() => new() { ["applyNetworkPolicyAmendment"] = new JsonObject { ["network_policy_amendment"] = new JsonObject { ["host"] = "example.invalid", ["action"] = "allow" } } };
    private static JsonObject Questions(string thread, string turn, string questions) => new()
    {
        ["threadId"] = thread, ["turnId"] = turn, ["itemId"] = "question-item", ["isBlocking"] = true, ["questions"] = JsonNode.Parse(questions),
    };
    private static JsonObject Elicitation(string thread, string turn, string schema) => new()
    {
        ["threadId"] = thread, ["turnId"] = turn, ["serverName"] = "test-server", ["mode"] = "form", ["message"] = "Test form", ["requestedSchema"] = JsonNode.Parse(schema),
    };
}
