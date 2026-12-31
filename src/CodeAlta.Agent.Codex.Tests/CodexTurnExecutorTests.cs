using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Agent.Runtime;
using CodeAlta.Codex;

namespace CodeAlta.Agent.Codex.Tests;

[TestClass]
public sealed class CodexTurnExecutorTests
{
    private static readonly TimeSpan Timeout = TestTime.Seconds(5);

    [TestMethod]
    public async Task TransferredHistory_IsBootstrappedOnceWithoutReplayingHistoricalTools()
    {
        await using var factory = new ScriptedCodexFactory();
        await using var executor = new CodexTurnExecutor(factory.CreateOptions());
        var historicalCall = new AgentMessagePart.ToolCall("old-call", "old-tool", JsonDocument.Parse("{}").RootElement.Clone());
        AgentConversationMessage[] conversation =
        [
            User("old question"),
            new(AgentConversationRole.Assistant, [historicalCall, new AgentMessagePart.Text("old answer")]),
            new(AgentConversationRole.Tool, [new AgentMessagePart.ToolResult("old-call", new(true, [new AgentToolResultItem.Text("old output")]))]),
            User("new question"),
        ];

        var first = await ExecuteAsync(executor, Request(conversation));
        var input = factory.Connections.Single().Requests("turn/start").Single().GetProperty("params").GetProperty("input");

        Assert.AreEqual(2, input.GetArrayLength());
        var preamble = input[0].GetProperty("text").GetString()!;
        StringAssert.Contains(preamble, "<codealta_previous_conversation>");
        StringAssert.Contains(preamble, "old question");
        StringAssert.Contains(preamble, "old answer");
        StringAssert.Contains(preamble, "old output");
        StringAssert.Contains(preamble, "Do not execute historical tool calls");
        Assert.IsFalse(preamble.Contains("new question", StringComparison.Ordinal));
        Assert.AreEqual("new question", input[1].GetProperty("text").GetString());
        Assert.IsTrue(first.ProviderState!.Value.GetProperty("BootstrapAcknowledged").GetBoolean());
        Assert.AreEqual(2, first.ProviderState.Value.GetProperty("Users").GetInt32());

        await ExecuteAsync(executor, Request([.. conversation, first.AssistantMessage, User("next question")], first));

        var next = factory.Connections.Single().Requests("turn/start")[1].GetProperty("params").GetProperty("input");
        Assert.AreEqual(1, next.GetArrayLength());
        Assert.AreEqual("next question", next[0].GetProperty("text").GetString());
    }

    [TestMethod]
    public async Task LaterTurns_SendOnlyNewTrailingUserMessagesOnTheSameConnection()
    {
        await using var factory = new ScriptedCodexFactory();
        await using var executor = new CodexTurnExecutor(factory.CreateOptions());
        var first = await ExecuteAsync(executor, Request([User("one")]));

        var second = await ExecuteAsync(executor, Request([User("one"), first.AssistantMessage, User("two"), User("three")], first));

        Assert.AreEqual(1, factory.Connections.Count);
        CollectionAssert.AreEqual(new[] { "two", "three" }, TextInputs(factory.Connections[0].Requests("turn/start")[1]));
        Assert.AreEqual(first.ProviderSessionId, second.ProviderSessionId);
        Assert.IsFalse(second.RequiresProviderFollowUp);
    }

    [TestMethod]
    public async Task ReplacedHistory_CreatesANewThreadAndBootstrapsOnlyReplacementContext()
    {
        await using var factory = new ScriptedCodexFactory();
        await using var executor = new CodexTurnExecutor(factory.CreateOptions());
        var first = await ExecuteAsync(executor, Request([User("original")]));

        var second = await ExecuteAsync(executor, Request([User("replacement"), Assistant("replacement answer"), User("followup")], first));

        Assert.AreEqual(2, factory.Connections.Count);
        Assert.AreNotEqual(first.ProviderSessionId, second.ProviderSessionId);
        Assert.AreEqual(1, factory.Connections[1].Requests("thread/start").Length);
        Assert.AreEqual(0, factory.Connections[1].Requests("thread/resume").Length);
        var input = TextInputs(factory.Connections[1].Requests("turn/start").Single());
        StringAssert.Contains(input[0], "replacement answer");
        Assert.IsFalse(input[0].Contains("original", StringComparison.Ordinal));
        Assert.AreEqual("followup", input[1]);
        await Assert.ThrowsAsync<IOException>(() => factory.Connections[0].Client.AccountReadAsync(new()));
    }

    [TestMethod]
    public async Task ChangedInstructions_CloseTheOldConnectionAndColdResumeWithFullDeveloperContext()
    {
        await using var factory = new ScriptedCodexFactory();
        await using var executor = new CodexTurnExecutor(factory.CreateOptions());
        var firstRequest = Request([User("one")]) with { SystemMessage = "system context", DeveloperInstructions = "first instructions" };
        var first = await ExecuteAsync(executor, firstRequest);

        var second = await ExecuteAsync(executor, Request([User("one"), first.AssistantMessage, User("two")], first) with
        {
            SystemMessage = "system context", DeveloperInstructions = "full changed instructions\nsecond line",
        });

        Assert.AreEqual(2, factory.Connections.Count);
        var initial = factory.Connections[0].Requests("thread/start").Single().GetProperty("params");
        var resumed = factory.Connections[1].Requests("thread/resume").Single().GetProperty("params");
        Assert.AreEqual("system context\n\nfirst instructions", initial.GetProperty("developerInstructions").GetString());
        Assert.AreEqual("system context\n\nfull changed instructions\nsecond line", resumed.GetProperty("developerInstructions").GetString());
        Assert.IsFalse(initial.TryGetProperty("baseInstructions", out _));
        Assert.IsFalse(resumed.TryGetProperty("baseInstructions", out _));
        Assert.AreEqual(first.ProviderSessionId, resumed.GetProperty("threadId").GetString());
        Assert.AreEqual(first.ProviderSessionId, second.ProviderSessionId);
        Assert.AreNotEqual(first.ProviderState!.Value.GetProperty("InstructionsHash").GetString(), second.ProviderState!.Value.GetProperty("InstructionsHash").GetString());
        Assert.IsEmpty(factory.Connections[0].Requests("thread/inject_items"));
        var update = factory.Connections[1].Requests("thread/inject_items").Single().GetProperty("params");
        Assert.AreEqual(first.ProviderSessionId, update.GetProperty("threadId").GetString());
        var item = update.GetProperty("items").EnumerateArray().Single();
        Assert.AreEqual("developer", item.GetProperty("role").GetString());
        StringAssert.Contains(item.GetProperty("content")[0].GetProperty("text").GetString()!, "full changed instructions\nsecond line");
        await Assert.ThrowsAsync<IOException>(() => factory.Connections[0].Client.AccountReadAsync(new()));
    }

    [TestMethod]
    public async Task ChangedSessionInstructions_ResumeTheSameThreadWithUpdatedContext()
    {
        await using var factory = new ScriptedCodexFactory();
        await using var executor = new CodexTurnExecutor(factory.CreateOptions());
        var first = await ExecuteAsync(executor, Request([User("one")]) with
        {
            SystemMessage = "system", DeveloperInstructions = "developer", SessionInstructions = "parent A",
        });
        var second = await ExecuteAsync(executor, Request([User("one"), first.AssistantMessage, User("two")], first) with
        {
            SystemMessage = "system", DeveloperInstructions = "developer", SessionInstructions = "parent B",
        });

        Assert.AreEqual(2, factory.Connections.Count);
        var start = factory.Connections[0].Requests("thread/start").Single().GetProperty("params");
        var resume = factory.Connections[1].Requests("thread/resume").Single().GetProperty("params");
        Assert.AreEqual("system\n\ndeveloper\n\nparent A", start.GetProperty("developerInstructions").GetString());
        Assert.AreEqual("system\n\ndeveloper\n\nparent B", resume.GetProperty("developerInstructions").GetString());
        var update = factory.Connections[1].Requests("thread/inject_items").Single().GetProperty("params");
        StringAssert.Contains(update.GetProperty("items")[0].GetProperty("content")[0].GetProperty("text").GetString()!, "parent B");
        var third = await ExecuteAsync(executor, Request([User("one"), first.AssistantMessage, User("two"), second.AssistantMessage, User("three")], second) with
        {
            SystemMessage = "system", DeveloperInstructions = "developer", SessionInstructions = "parent B",
        });
        Assert.AreEqual(second.ProviderSessionId, third.ProviderSessionId);
        Assert.AreEqual(1, factory.Connections.Sum(server => server.Requests("thread/inject_items").Length));
        Assert.AreEqual(first.ProviderSessionId, resume.GetProperty("threadId").GetString());
        Assert.AreEqual(first.ProviderSessionId, second.ProviderSessionId);
        Assert.AreNotEqual(first.ProviderState!.Value.GetProperty("InstructionsHash").GetString(), second.ProviderState!.Value.GetProperty("InstructionsHash").GetString());
    }

    [TestMethod]
    public async Task InstructionChange_RejectionStopsBeforeSubmissionAndCanBeRetried()
    {
        await using var factory = new ScriptedCodexFactory();
        await using var executor = new CodexTurnExecutor(factory.CreateOptions());
        var first = await ExecuteAsync(executor, Request([User("one")]) with { SessionInstructions = "previous" });
        factory.Configure = server => server.OnRequest = async (fake, frame) =>
        {
            if (frame.GetProperty("method").GetString() != "thread/inject_items") return false;
            await fake.ErrorAsync(frame, -32602, "Rejected update");
            return true;
        };
        var next = Request([User("one"), first.AssistantMessage, User("two")], first);
        await Assert.ThrowsExactlyAsync<CodexRpcException>(() => ExecuteAsync(executor, next));
        Assert.IsEmpty(factory.Connections[1].Requests("turn/start"));
        factory.Configure = null;
        var second = await ExecuteAsync(executor, next);
        Assert.AreEqual(first.ProviderSessionId, second.ProviderSessionId);
        var cleared = factory.Connections[2].Requests("thread/inject_items").Single().GetProperty("params");
        StringAssert.Contains(cleared.GetProperty("items")[0].GetProperty("content")[0].GetProperty("text").GetString()!, "no longer apply");
        CollectionAssert.AreEqual(new[] { "two" }, TextInputs(factory.Connections[2].Requests("turn/start").Single()));
    }

    [TestMethod]
    public async Task FreshExecutor_ResumesCheckpointedThreadWithoutReplayingHistory()
    {
        await using var factory = new ScriptedCodexFactory();
        AgentTurnResponse first;
        await using (var executor = new CodexTurnExecutor(factory.CreateOptions()))
            first = await ExecuteAsync(executor, Request([User("one")]) with { DeveloperInstructions = "canonical instructions" });
        await using var resumedExecutor = new CodexTurnExecutor(factory.CreateOptions());

        var second = await ExecuteAsync(resumedExecutor, Request([User("one"), first.AssistantMessage, User("two")], first) with { DeveloperInstructions = "canonical instructions" });

        Assert.AreEqual(2, factory.Connections.Count);
        var resumed = factory.Connections[1].Requests("thread/resume").Single().GetProperty("params");
        Assert.AreEqual(first.ProviderSessionId, resumed.GetProperty("threadId").GetString());
        Assert.AreEqual("canonical instructions", resumed.GetProperty("developerInstructions").GetString());
        CollectionAssert.AreEqual(new[] { "two" }, TextInputs(factory.Connections[1].Requests("turn/start").Single()));
        Assert.AreEqual(first.ProviderSessionId, second.ProviderSessionId);
    }

    [TestMethod]
    public async Task Images_MapInlineRemoteAndFileContentToNativeInputs()
    {
        await using var factory = new ScriptedCodexFactory();
        await using var executor = new CodexTurnExecutor(factory.CreateOptions());
        var path = Path.Combine(Path.GetTempPath(), "codex-test-image.png");
        var request = Request([new(AgentConversationRole.User,
        [
            new AgentMessagePart.Text("inspect images"),
            new AgentMessagePart.Data("AQID", "image/png"),
            new AgentMessagePart.Uri("https://example.invalid/image.jpg", "image/jpeg"),
            new AgentMessagePart.Uri(new Uri(path).AbsoluteUri, "image/png"),
        ])]);

        await ExecuteAsync(executor, request);

        var input = factory.Connections[0].Requests("turn/start").Single().GetProperty("params").GetProperty("input");
        Assert.AreEqual(4, input.GetArrayLength());
        Assert.AreEqual("text", input[0].GetProperty("type").GetString());
        Assert.AreEqual("image", input[1].GetProperty("type").GetString());
        Assert.AreEqual("data:image/png;base64,AQID", input[1].GetProperty("url").GetString());
        Assert.AreEqual("https://example.invalid/image.jpg", input[2].GetProperty("url").GetString());
        Assert.AreEqual("localImage", input[3].GetProperty("type").GetString());
        Assert.AreEqual(path, input[3].GetProperty("path").GetString());
    }

    [TestMethod]
    public async Task UnsupportedInput_FailsBeforeNativeTurnStart()
    {
        await using var factory = new ScriptedCodexFactory();
        await using var executor = new CodexTurnExecutor(factory.CreateOptions());

        await Assert.ThrowsExactlyAsync<NotSupportedException>(() => ExecuteAsync(executor, Request([new(AgentConversationRole.User, [new AgentMessagePart.Data("AQID", "application/pdf")])])));

        Assert.AreEqual(0, factory.Connections.Single().Requests("turn/start").Length);
    }

    [TestMethod]
    public async Task ParallelNativeTools_ReturnObservedResultsWithoutExecutingRegisteredHandlers()
    {
        await using var factory = new ScriptedCodexFactory
        {
            Configure = server => server.OnTurn = async (fake, _, turnId) =>
            {
                await fake.ItemAsync("item/started", turnId, ScriptedCodexServer.Command("first", "inProgress"));
                await fake.ItemAsync("item/started", turnId, ScriptedCodexServer.Command("second", "inProgress"));
                await fake.ItemAsync("item/started", turnId, ScriptedCodexServer.Command("first", "inProgress"));
                await fake.ItemAsync("item/completed", turnId, ScriptedCodexServer.Command("second", "completed", "second output"));
                await fake.ItemAsync("item/completed", turnId, ScriptedCodexServer.Command("first", "completed", "first output"));
                await fake.TextTurnAsync(turnId, "both done");
            },
        };
        await using var executor = new CodexTurnExecutor(factory.CreateOptions());
        var executions = 0;
        var registered = new AgentToolDefinition(new("codex_native", "Never run twice", JsonDocument.Parse("{}").RootElement.Clone()), (_, _) =>
        {
            Interlocked.Increment(ref executions);
            return Task.FromResult(new AgentToolResult(true, []));
        });
        var conversation = new List<AgentConversationMessage> { User("run commands") };
        var first = await ExecuteAsync(executor, Request(conversation));
        var firstCall = first.AssistantMessage.Parts.OfType<AgentMessagePart.ToolCall>().Single();
        Assert.AreEqual("codex:thread-1:turn-1:first", firstCall.CallId);
        Assert.IsTrue(first.RequiresProviderFollowUp);
        var firstResult = await ResolveAsync(executor, firstCall, registered);
        Assert.AreEqual("first output", firstResult.Items.OfType<AgentToolResultItem.Text>().Single().Value);
        conversation.AddRange([first.AssistantMessage, new(AgentConversationRole.Tool, [new AgentMessagePart.ToolResult(firstCall.CallId, firstResult)])]);

        var second = await ExecuteAsync(executor, Request(conversation, first));
        var secondCall = second.AssistantMessage.Parts.OfType<AgentMessagePart.ToolCall>().Single();
        Assert.AreEqual("codex:thread-1:turn-1:second", secondCall.CallId);
        var secondResult = await ResolveAsync(executor, secondCall, registered);
        Assert.AreEqual("second output", secondResult.Items.OfType<AgentToolResultItem.Text>().Single().Value);
        conversation.AddRange([second.AssistantMessage, new(AgentConversationRole.Tool, [new AgentMessagePart.ToolResult(secondCall.CallId, secondResult)])]);

        var final = await ExecuteAsync(executor, Request(conversation, second));

        Assert.AreEqual("both done", final.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
        Assert.IsFalse(final.RequiresProviderFollowUp);
        Assert.AreEqual(0, executions);
        Assert.AreEqual(1, factory.Connections[0].Requests("turn/start").Length);
        Assert.AreSame(firstResult, await ResolveAsync(executor, firstCall, registered));
    }

    [TestMethod]
    [DataRow("failed", null)]
    [DataRow("completed", 7)]
    public async Task FailedNativeTool_ProjectsFailureWithoutStartingAnotherNativeTurn(string status, int? exitCode)
    {
        await using var factory = new ScriptedCodexFactory
        {
            Configure = server => server.OnTurn = async (fake, _, turnId) =>
            {
                await fake.ItemAsync("item/started", turnId, ScriptedCodexServer.Command("failed", "inProgress"));
                var completed = ScriptedCodexServer.Command("failed", status, "exit 7");
                completed["exitCode"] = exitCode;
                await fake.ItemAsync("item/completed", turnId, completed);
                await fake.TextTurnAsync(turnId, "command failed");
            },
        };
        await using var executor = new CodexTurnExecutor(factory.CreateOptions());
        var segment = await ExecuteAsync(executor, Request([User("run")]));

        var call = segment.AssistantMessage.Parts.OfType<AgentMessagePart.ToolCall>().Single();
        var result = await ResolveAsync(executor, call);
        await AssertFinalAfterToolAsync(executor, segment, call, result, "command failed");

        Assert.IsFalse(result.Success);
        Assert.AreEqual("exit 7", result.Items.OfType<AgentToolResultItem.Text>().Single().Value);
        StringAssert.Contains(result.Error!, "failed");
        Assert.AreEqual(1, factory.Connections[0].Requests("turn/start").Length);
    }

    [TestMethod]
    [DataRow("fileChange", "completed", true)]
    [DataRow("fileChange", "declined", false)]
    [DataRow("mcpToolCall", "completed", true)]
    [DataRow("mcpToolCall", "failed", false)]
    public async Task NativeFileAndMcpOutcomes_PreserveDetailsAndNeverRunRegisteredTools(string type, string status, bool success)
    {
        JsonObject Item(string state) => type == "fileChange"
            ? new() { ["type"] = type, ["id"] = "native", ["status"] = state, ["changes"] = new JsonArray(new JsonObject { ["path"] = "/workspace/test.cs", ["kind"] = new JsonObject { ["type"] = "add" }, ["diff"] = "+native change" }) }
            : new() { ["type"] = type, ["id"] = "native", ["status"] = state, ["server"] = "native-server", ["tool"] = "native-tool", ["arguments"] = new JsonObject(), ["result"] = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "native result" }) } };
        await using var factory = new ScriptedCodexFactory
        {
            Configure = server => server.OnTurn = async (fake, _, turnId) =>
            {
                await fake.ItemAsync("item/started", turnId, Item("inProgress"));
                await fake.ItemAsync("item/completed", turnId, Item(status));
                await fake.TextTurnAsync(turnId, "done");
            },
        };
        await using var executor = new CodexTurnExecutor(factory.CreateOptions());
        var response = await ExecuteAsync(executor, Request([User("run")]));
        var call = response.AssistantMessage.Parts.OfType<AgentMessagePart.ToolCall>().Single();
        var executions = 0;
        var registered = new AgentToolDefinition(new("codex_native", "Must not run", JsonDocument.Parse("{}").RootElement.Clone()), (_, _) =>
        {
            executions++;
            return Task.FromResult(new AgentToolResult(true, []));
        });

        var result = await ResolveAsync(executor, call, registered);
        await AssertFinalAfterToolAsync(executor, response, call, result, "done");

        Assert.AreEqual(success, result.Success);
        using var details = JsonDocument.Parse(result.Items.OfType<AgentToolResultItem.Text>().Single().Value);
        Assert.AreEqual(type, details.RootElement.GetProperty("type").GetString());
        Assert.AreEqual(status, details.RootElement.GetProperty("status").GetString());
        if (type == "fileChange") Assert.AreEqual("+native change", details.RootElement.GetProperty("changes")[0].GetProperty("diff").GetString());
        else Assert.AreEqual("native result", details.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());
        Assert.AreEqual(0, executions);
        Assert.AreEqual("codex:thread-1:turn-1:native", call.CallId);
        Assert.AreEqual(1, factory.Connections[0].Requests("turn/start").Length);
    }

    [TestMethod]
    public async Task PendingNativeTool_DeliversCommandProgressBeforeItsOutcome()
    {
        await using var factory = new ScriptedCodexFactory
        {
            Configure = server => server.OnTurn = (fake, _, turnId) => fake.ItemAsync("item/started", turnId, ScriptedCodexServer.Command("running", "inProgress")),
        };
        await using var executor = new CodexTurnExecutor(factory.CreateOptions());
        var segment = await ExecuteAsync(executor, Request([User("run")]));
        var call = segment.AssistantMessage.Parts.OfType<AgentMessagePart.ToolCall>().Single();
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var invocation = new AgentToolInvocation(new("codex-server"), "session", call.CallId, call.Name, call.Arguments,
            (update, _) => { received.TrySetResult(update.Delta); return ValueTask.CompletedTask; });
        var pending = executor.ResolveTool("session", call, null)!.Handler(invocation, CancellationToken.None);

        await factory.Connections[0].NotifyAsync("item/commandExecution/outputDelta", new JsonObject
        {
            ["threadId"] = "thread-1", ["turnId"] = "turn-1", ["itemId"] = "running", ["delta"] = "running output",
        });
        Assert.AreEqual("running output", await received.Task.WithinAsync(Timeout));
        Assert.IsFalse(pending.IsCompleted, "Progress must be delivered while the native command is running.");
        await factory.Connections[0].ItemAsync("item/completed", "turn-1", ScriptedCodexServer.Command("running", "completed", "final output"));

        var result = await pending.WithinAsync(Timeout);

        Assert.AreEqual("final output", result.Items.OfType<AgentToolResultItem.Text>().Single().Value);
        Assert.IsTrue(result.Success);
        Assert.AreEqual(1, factory.Connections[0].Requests("turn/start").Length);
    }

    [TestMethod]
    public async Task NativeEvents_ProjectTextReasoningPlanDiffAndUsageWithStableIdentities()
    {
        await using var factory = new ScriptedCodexFactory
        {
            Configure = server => server.OnTurn = async (fake, _, turnId) =>
            {
                await fake.NotifyAsync("item/agentMessage/delta", new JsonObject { ["threadId"] = fake.ThreadId, ["turnId"] = turnId, ["itemId"] = "answer", ["delta"] = "text delta" });
                await fake.NotifyAsync("item/reasoning/summaryTextDelta", new JsonObject { ["threadId"] = fake.ThreadId, ["turnId"] = turnId, ["itemId"] = "reason", ["summaryIndex"] = 0, ["delta"] = "summary delta" });
                await fake.NotifyAsync("item/reasoning/textDelta", new JsonObject { ["threadId"] = fake.ThreadId, ["turnId"] = turnId, ["itemId"] = "reason", ["contentIndex"] = 0, ["delta"] = "reasoning delta" });
                await fake.ItemAsync("item/completed", turnId, new JsonObject { ["type"] = "reasoning", ["id"] = "reason", ["content"] = new JsonArray("full reasoning"), ["summary"] = new JsonArray("full summary") });
                await fake.ItemAsync("item/completed", turnId, new JsonObject { ["type"] = "plan", ["id"] = "plan", ["text"] = "full plan" });
                await fake.NotifyAsync("turn/plan/updated", new JsonObject { ["threadId"] = fake.ThreadId, ["turnId"] = turnId, ["explanation"] = "plan explanation", ["plan"] = new JsonArray(new JsonObject { ["step"] = "first", ["status"] = "inProgress" }) });
                await fake.NotifyAsync("turn/diff/updated", new JsonObject { ["threadId"] = fake.ThreadId, ["turnId"] = turnId, ["diff"] = "diff content" });
                var tokens = new JsonObject { ["inputTokens"] = 100, ["outputTokens"] = 12, ["cachedInputTokens"] = 50, ["reasoningOutputTokens"] = 3, ["totalTokens"] = 112 };
                await fake.NotifyAsync("thread/tokenUsage/updated", new JsonObject
                {
                    ["threadId"] = fake.ThreadId, ["turnId"] = turnId,
                    ["tokenUsage"] = new JsonObject { ["last"] = tokens.DeepClone(), ["total"] = tokens, ["modelContextWindow"] = 2000 },
                });
                await fake.TextTurnAsync(turnId, "full answer");
            },
        };
        await using var executor = new CodexTurnExecutor(factory.CreateOptions());
        var deltas = new List<AgentTurnDelta>();
        var updates = new List<AgentTurnSessionUpdate>();

        var response = await executor.ExecuteTurnAsync(Request([User("one")]), (delta, _) => { deltas.Add(delta); return ValueTask.CompletedTask; },
            (update, _) => { updates.Add(update); return ValueTask.CompletedTask; }).WithinAsync(Timeout);

        CollectionAssert.AreEqual(new[] { AgentContentKind.Assistant, AgentContentKind.ReasoningSummary, AgentContentKind.Reasoning, AgentContentKind.Plan }, deltas.Select(delta => delta.Kind).ToArray());
        CollectionAssert.AreEqual(new[] { "text delta", "summary delta", "reasoning delta", "full plan" }, deltas.Select(delta => delta.Text).ToArray());
        CollectionAssert.AreEqual(new[] { "codex:thread-1:turn-1:answer", "codex:thread-1:turn-1:reason", "codex:thread-1:turn-1:reason", "codex:thread-1:turn-1:plan" }, deltas.Select(delta => delta.ContentId).ToArray());
        Assert.AreEqual("full reasoning", response.AssistantMessage.Parts.OfType<AgentMessagePart.Reasoning>().Single().Value);
        CollectionAssert.AreEqual(new[] { "full summary" }, response.AssistantMessage.Parts.OfType<AgentMessagePart.Reasoning>().Single().SummaryParts!.ToArray());
        Assert.AreEqual("full answer", response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
        CollectionAssert.AreEqual(new[] { AgentSessionUpdateKind.Info, AgentSessionUpdateKind.DiffUpdated }, updates.Select(update => update.Kind).ToArray());
        Assert.AreEqual("diff content", updates[1].Details!.Value.GetProperty("diff").GetString());
        Assert.IsNotNull(response.Usage);
        Assert.AreEqual(100L, response.Usage.CurrentTokens);
        Assert.AreEqual(2000L, response.Usage.TokenLimit);
        Assert.AreEqual(12L, response.Usage.LastOperation!.OutputTokens);
        Assert.AreEqual(50L, response.Usage.LastOperation.CachedInputTokens);
        Assert.AreEqual(3L, response.Usage.LastOperation.ReasoningTokens);
        Assert.AreEqual(AgentUsageSource.CodexSessionTokenUsageUpdated, response.Usage.Source);
    }

    [TestMethod]
    public async Task NativeCompactionThenColdResume_ReappliesCanonicalDeveloperInstructions()
    {
        await using var factory = new ScriptedCodexFactory
        {
            Configure = server => server.OnTurn = async (fake, _, turnId) =>
            {
                await fake.ItemAsync("item/completed", turnId, new JsonObject { ["type"] = "contextCompaction", ["id"] = "compact" });
                await fake.TextTurnAsync(turnId, "after compaction");
            },
        };
        AgentTurnResponse first;
        await using (var executor = new CodexTurnExecutor(factory.CreateOptions()))
            first = await ExecuteAsync(executor, Request([User("one")]) with { DeveloperInstructions = "canonical after compaction" });
        await using var resumed = new CodexTurnExecutor(factory.CreateOptions());

        await ExecuteAsync(resumed, Request([User("one"), first.AssistantMessage, User("two")], first) with { DeveloperInstructions = "canonical after compaction" });

        Assert.AreEqual("canonical after compaction", factory.Connections[1].Requests("thread/resume").Single().GetProperty("params").GetProperty("developerInstructions").GetString());
        Assert.AreEqual(0, factory.Connections.Sum(server => server.Requests("thread/inject_items").Length));
    }

    [TestMethod]
    public async Task UnknownNativeItemContract_FailsClosedWithoutReplay()
    {
        await using var factory = new ScriptedCodexFactory
        {
            Configure = server => server.OnTurn = (fake, _, turnId) => fake.ItemAsync("item/completed", turnId, new JsonObject { ["type"] = "futureUnrecognizedNativeTool", ["id"] = "future" }),
        };
        await using var executor = new CodexTurnExecutor(factory.CreateOptions());

        var error = await Assert.ThrowsAsync<IOException>(() => ExecuteAsync(executor, Request([User("one")])));

        StringAssert.Contains(error.Message, "unsupported item or terminal contract");
        Assert.AreEqual(1, factory.Connections[0].Requests("turn/start").Length);
    }

    [TestMethod]
    public async Task ForeignThreadEvents_AreIgnoredAndItsToolIdentityIsRejected()
    {
        await using var factory = new ScriptedCodexFactory
        {
            Configure = server => server.OnTurn = async (fake, _, turnId) =>
            {
                await fake.ItemAsync("item/started", turnId, ScriptedCodexServer.Command("foreign", "inProgress"), "unrelated-thread");
                await fake.ItemAsync("item/completed", turnId, ScriptedCodexServer.Command("foreign", "completed", "foreign output"), "unrelated-thread");
                await fake.ItemAsync("item/completed", turnId, new JsonObject { ["type"] = "agentMessage", ["id"] = "foreign-text", ["text"] = "foreign answer" }, "unrelated-thread");
                await fake.CompleteAsync(turnId, threadId: "unrelated-thread");
                await fake.TextTurnAsync(turnId, "owned answer");
            },
        };
        await using var executor = new CodexTurnExecutor(factory.CreateOptions());

        var response = await ExecuteAsync(executor, Request([User("one")]));

        Assert.AreEqual("owned answer", response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
        Assert.AreEqual(0, response.AssistantMessage.Parts.OfType<AgentMessagePart.ToolCall>().Count());
        Assert.ThrowsExactly<InvalidOperationException>(() => executor.ResolveTool("session", new("codex:unrelated-thread:turn-1:foreign", "codex_native", JsonDocument.Parse("{}").RootElement.Clone()), null));
    }

    [TestMethod]
    public async Task NativeChildBinding_IsRejectedBeforeNewInputIsSent()
    {
        await using var factory = new ScriptedCodexFactory();
        AgentTurnResponse first;
        await using (var executor = new CodexTurnExecutor(factory.CreateOptions()))
            first = await ExecuteAsync(executor, Request([User("one")]));
        factory.Configure = server => server.CanAcceptDirectInput = false;
        await using var resumed = new CodexTurnExecutor(factory.CreateOptions());

        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => ExecuteAsync(resumed, Request([User("one"), first.AssistantMessage, User("two")], first)));

        StringAssert.Contains(error.Message, "native child");
        Assert.AreEqual(1, factory.Connections[1].Requests("thread/resume").Length);
        Assert.AreEqual(0, factory.Connections[1].Requests("turn/start").Length);
    }

    [TestMethod]
    public async Task Checkpoints_RecordBindingAndInputIntentBeforeTurnStart()
    {
        var order = new ConcurrentQueue<string>();
        var checkpoints = new ConcurrentQueue<JsonElement>();
        await using var factory = new ScriptedCodexFactory
        {
            Configure = server => server.OnRequest = (_, frame) =>
            {
                order.Enqueue(frame.GetProperty("method").GetString()!);
                return Task.FromResult(false);
            },
        };
        await using var executor = new CodexTurnExecutor(factory.CreateOptions());
        var request = Request([User("one")]) with
        {
            CommitProviderCheckpoint = (_, state, _) =>
            {
                checkpoints.Enqueue(state.Clone());
                order.Enqueue(state.GetProperty("InputPending").GetBoolean() ? "pending-checkpoint" : "checkpoint");
                return ValueTask.CompletedTask;
            },
        };

        await ExecuteAsync(executor, request);

        CollectionAssert.AreEqual(new[] { "thread/start", "checkpoint", "pending-checkpoint", "turn/start", "pending-checkpoint", "checkpoint" }, order.Where(item => item is "thread/start" or "turn/start" or "checkpoint" or "pending-checkpoint").ToArray());
        var states = checkpoints.ToArray();
        Assert.AreEqual("thread-1", states[0].GetProperty("ThreadId").GetString());
        Assert.IsFalse(states[0].GetProperty("BootstrapAcknowledged").GetBoolean());
        Assert.AreEqual("run", states[1].GetProperty("InputAttemptId").GetString());
        Assert.AreEqual("turn-1", states[2].GetProperty("TurnId").GetString());
        Assert.IsTrue(states[2].GetProperty("BootstrapAcknowledged").GetBoolean());
        Assert.IsFalse(states[3].GetProperty("InputPending").GetBoolean());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CheckpointFailure_PreventsNativeCodingEffects(bool failAtInputIntent)
    {
        await using var factory = new ScriptedCodexFactory();
        await using var executor = new CodexTurnExecutor(factory.CreateOptions());
        var request = Request([User("one")]) with
        {
            CommitProviderCheckpoint = (_, state, _) => state.GetProperty("InputPending").GetBoolean() == failAtInputIntent
                ? ValueTask.FromException(new IOException("checkpoint persistence failed")) : ValueTask.CompletedTask,
        };

        var error = await Assert.ThrowsExactlyAsync<IOException>(() => ExecuteAsync(executor, request));

        Assert.AreEqual("checkpoint persistence failed", error.Message);
        Assert.AreEqual(0, factory.Connections[0].Requests("turn/start").Length);
        Assert.AreEqual(0, factory.Connections[0].Requests("turn/interrupt").Length);
    }

    [TestMethod]
    public async Task LostInputAcknowledgement_LeavesUncertainAttemptAndDoesNotReplayIt()
    {
        var checkpoints = new List<JsonElement>();
        await using var factory = new ScriptedCodexFactory
        {
            Configure = server => server.OnRequest = (fake, frame) =>
            {
                if (frame.GetProperty("method").GetString() != "turn/start") return Task.FromResult(false);
                fake.Disconnect();
                return Task.FromResult(true);
            },
        };
        await using var executor = new CodexTurnExecutor(factory.CreateOptions());
        var request = Request([User("one")]) with
        {
            CommitProviderCheckpoint = (_, state, _) => { checkpoints.Add(state.Clone()); return ValueTask.CompletedTask; },
        };
        await Assert.ThrowsAsync<IOException>(() => ExecuteAsync(executor, request));
        Assert.IsTrue(checkpoints.Last().GetProperty("InputPending").GetBoolean());
        Assert.IsFalse(checkpoints.Last().GetProperty("BootstrapAcknowledged").GetBoolean());

        factory.Configure = null;
        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => ExecuteAsync(executor, request));

        StringAssert.Contains(error.Message, "uncertain");
        Assert.AreEqual(1, factory.Connections.Sum(server => server.Requests("turn/start").Length));
    }

    [TestMethod]
    public async Task FailedTerminalOutcome_IsReportedAndConnectionIsRetired()
    {
        await using var factory = new ScriptedCodexFactory { Configure = server => server.OnTurn = (fake, _, turnId) => fake.CompleteAsync(turnId, "failed", "native failure") };
        await using var executor = new CodexTurnExecutor(factory.CreateOptions());

        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => ExecuteAsync(executor, Request([User("one")])));

        Assert.AreEqual("native failure", error.Message);
        await Assert.ThrowsAsync<IOException>(() => factory.Connections[0].Client.AccountReadAsync(new()));
    }

    [TestMethod]
    public async Task Cancellation_InterruptsOnlyTheOwnedTurnAndClosesItsConnection()
    {
        await using var factory = new ScriptedCodexFactory { Configure = server => server.OnTurn = static (_, _, _) => Task.CompletedTask };
        await using var executor = new CodexTurnExecutor(factory.CreateOptions());
        using var cancellation = new CancellationTokenSource();
        var acknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = Request([User("one")]) with { CommitProviderCheckpoint = (_, state, _) =>
        {
            if (state.TryGetProperty("TurnId", out _)) acknowledged.TrySetResult();
            return ValueTask.CompletedTask;
        } };
        var pending = executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask, cancellation.Token);
        await acknowledged.Task.WithinAsync(Timeout);
        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => pending.WithinAsync(Timeout));

        var interruption = factory.Connections[0].Requests("turn/interrupt").Single().GetProperty("params");
        Assert.AreEqual("thread-1", interruption.GetProperty("threadId").GetString());
        Assert.AreEqual("turn-1", interruption.GetProperty("turnId").GetString());
        await Assert.ThrowsAsync<IOException>(() => factory.Connections[0].Client.AccountReadAsync(new()));
    }

    [TestMethod]
    public async Task SessionCleanup_RetiresOnlyTheRequestedSession()
    {
        await using var factory = new ScriptedCodexFactory();
        await using var executor = new CodexTurnExecutor(factory.CreateOptions());
        var first = await ExecuteAsync(executor, Request([User("one")]));
        var second = await ExecuteAsync(executor, Request([User("other")]) with { SessionId = "other-session" });

        await executor.DisposeProviderSessionAsync("session");

        await Assert.ThrowsAsync<IOException>(() => factory.Connections[0].Client.AccountReadAsync(new()));
        var other = await ExecuteAsync(executor, Request([User("other"), second.AssistantMessage, User("next")], second) with { SessionId = "other-session" });
        Assert.AreEqual(second.ProviderSessionId, other.ProviderSessionId);
        Assert.AreEqual(2, factory.Connections.Count);
        Assert.AreNotEqual(first.ProviderSessionId, other.ProviderSessionId);
    }

    [TestMethod]
    public async Task ReadOnlySession_RejectsNativeExecutionBeforeStartingCodex()
    {
        await using var factory = new ScriptedCodexFactory();
        await using var executor = new CodexTurnExecutor(factory.CreateOptions());
        var request = Request([User("inspect")]) with { ToolInterceptor = Runtime.Tools.AgentToolInterceptor.ReadOnly(null) };

        await Assert.ThrowsExactlyAsync<NotSupportedException>(() => ExecuteAsync(executor, request));
        Assert.AreEqual(0, factory.Connections.Count);
    }

    [TestMethod]
    public async Task StandaloneCompactionRequests_AreRejectedWithoutConnecting()
    {
        await using var factory = new ScriptedCodexFactory();
        await using var executor = new CodexTurnExecutor(factory.CreateOptions());

        await Assert.ThrowsExactlyAsync<NotSupportedException>(() => ExecuteAsync(executor, Request([User("summarize")]) with { IsStandalone = true }));

        Assert.AreEqual(0, factory.Connections.Count);
    }

    internal static AgentTurnRequest Request(IReadOnlyList<AgentConversationMessage> conversation, AgentTurnResponse? previous = null) => new()
    {
        Provider = new() { ProtocolFamily = CodexModelProviderRuntime.ProviderType, ProviderKey = "codex-server", DisplayName = "Codex App Server", TransportKind = AgentTransportKind.CodexAppServer },
        ProviderId = new("codex-server"), SessionId = "session", RunId = new("run"), ModelId = "test-model",
        WorkingDirectory = Path.GetTempPath(), Conversation = conversation, Tools = [],
        State = new() { SessionId = "session", ProviderSessionId = previous?.ProviderSessionId, ProviderState = previous?.ProviderState, UpdatedAt = DateTimeOffset.UtcNow },
    };
    internal static AgentConversationMessage User(string text) => new(AgentConversationRole.User, [new AgentMessagePart.Text(text)]);
    internal static AgentConversationMessage Assistant(string text) => new(AgentConversationRole.Assistant, [new AgentMessagePart.Text(text)]);
    internal static Task<AgentTurnResponse> ExecuteAsync(CodexTurnExecutor executor, AgentTurnRequest request)
        => executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask).WithinAsync(Timeout);
    private static string[] TextInputs(JsonElement frame) => frame.GetProperty("params").GetProperty("input").EnumerateArray().Select(item => item.GetProperty("text").GetString()!).ToArray();
    // A native tool outcome can arrive before the last assistant message. Consume that message
    // before disposing the executor, so the scripted server can finish writing the turn.
    private static async Task AssertFinalAfterToolAsync(CodexTurnExecutor executor, AgentTurnResponse segment,
        AgentMessagePart.ToolCall call, AgentToolResult result, string expected)
    {
        var final = await ExecuteAsync(executor, Request([User("run"), segment.AssistantMessage,
            new(AgentConversationRole.Tool, [new AgentMessagePart.ToolResult(call.CallId, result)])], segment));
        Assert.AreEqual(expected, final.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
        Assert.IsFalse(final.RequiresProviderFollowUp);
    }

    private static Task<AgentToolResult> ResolveAsync(CodexTurnExecutor executor, AgentMessagePart.ToolCall call, AgentToolDefinition? registered = null)
    {
        var tool = executor.ResolveTool("session", call, registered)!;
        return tool.Handler(new(new("codex-server"), "session", call.CallId, call.Name, call.Arguments), CancellationToken.None).WithinAsync(Timeout);
    }
}
