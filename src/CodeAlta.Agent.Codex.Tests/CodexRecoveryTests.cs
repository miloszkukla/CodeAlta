using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Agent.Runtime;
using CodeAlta.Codex;

namespace CodeAlta.Agent.Codex.Tests;

[TestClass]
public sealed class CodexRecoveryTests
{
    [TestMethod]
    public async Task MissingItemIndex_UsesFullTurnHistoryWithoutRepeatingATool()
    {
        await using var fixture = new CodexRecoveryFixture();
        var result = CodexBridgeTests.Result("recorded");
        await fixture.InitializeAsync(fixture.Binding(fixture.Invocation(result)), fixture.PendingHistory());
        fixture.Factory.Configure = server =>
        {
            fixture.History(server);
            server.NativeTurns[0]["itemsView"] = "full";
            server.NativeTurns[0]["items"] = new JsonArray(fixture.Dynamic("completed", result));
            server.OnRequest = async (fake, request) =>
            {
                if (request.GetProperty("method").GetString() != "thread/items/list") return false;
                await fake.ErrorAsync(request, -32601, "No item index");
                return true;
            };
        };

        await fixture.RecoverAsync();
        Assert.AreEqual(1, fixture.Server.Requests("thread/turns/list").Length);
        Assert.IsEmpty(fixture.Server.Requests("thread/inject_items"));
        Assert.IsEmpty(fixture.Server.Requests("turn/start"));
    }

    [TestMethod]
    public async Task FreshCoreResume_RestoresObservedLedgerResultBeforeGenericReplay()
    {
        var executions = 0;
        await using var fixture = new CodexRecoveryFixture();
        var result = CodexBridgeTests.Result("durable observed outcome");
        await fixture.InitializeAsync(fixture.Binding(fixture.Invocation(result)), fixture.PendingHistory());
        fixture.Context = fixture.Context with { Options = new() { ProviderKey = fixture.Context.Provider.ProviderKey, Model = "test-model", WorkingDirectory = fixture.Path, OnPermissionRequest = fixture.Context.Options.OnPermissionRequest,
            Tools = [CodexBridgeTests.Tool("count", (_, _) => { executions++; return Task.FromResult(result); })] } };
        fixture.Factory.Configure = server => fixture.History(server, fixture.Dynamic("completed", result));

        var session = await fixture.ResumeCoreAsync();

        var history = await session.GetHistoryAsync();
        var raw = history.OfType<AgentRawEvent>().Single(item => item.BackendEventType == "local.toolMessage");
        var observed = raw.Raw.Deserialize(AgentJsonSerializerContext.Default.AgentConversationMessage)!.Parts.OfType<AgentMessagePart.ToolResult>().Single();
        Assert.AreEqual(fixture.Call.CallId, observed.CallId);
        Assert.IsTrue(observed.Result.Success);
        Assert.AreEqual(AgentToolResultOrigin.Observed, observed.Result.Origin);
        Assert.AreEqual("durable observed outcome", observed.Result.Items.OfType<AgentToolResultItem.Text>().Single().Value);
        Assert.AreEqual(0, executions);
        Assert.AreEqual(0, fixture.Server.Requests("thread/inject_items").Length);
        Assert.AreEqual(0, fixture.Server.Requests("turn/start").Length);
        Assert.AreEqual(0, fixture.Server.Requests("turn/steer").Length);
        Assert.IsTrue(fixture.Server.Requests("thread/items/list").Length >= 2, "Native items must be reconciled across page boundaries.");
    }

    [TestMethod]
    public async Task CanonicalObservedResult_RepairsTheLedgerWithoutExecutingTheHandler()
    {
        await using var fixture = new CodexRecoveryFixture();
        var result = CodexBridgeTests.Result("canonical crash-window outcome");
        await fixture.InitializeAsync(fixture.Binding(fixture.Invocation()), [.. fixture.PendingHistory(), fixture.ToolEvent(result)]);
        fixture.Factory.Configure = server => fixture.History(server, fixture.Dynamic("completed", result));

        var recovered = await fixture.RecoverAsync();

        var binding = fixture.ReadBinding(recovered.State);
        Assert.IsNotNull(binding.Invocations.Single().Result);
        Assert.AreEqual("canonical crash-window outcome", binding.Invocations.Single().Result!.Items.OfType<AgentToolResultItem.Text>().Single().Value);
        Assert.AreEqual(1, recovered.History.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.toolMessage"));
        Assert.AreEqual(0, fixture.Server.Requests("thread/inject_items").Length);
        Assert.AreEqual(0, fixture.Server.Requests("turn/start").Length);
    }

    [TestMethod]
    public async Task SyntheticAbortedResult_DoesNotBecomeAnObservedNativeOutcome()
    {
        await using var fixture = new CodexRecoveryFixture();
        var synthetic = new AgentToolResult(false, [new AgentToolResultItem.Text("aborted during generic replay")]) { Origin = AgentToolResultOrigin.SyntheticRecovery };
        await fixture.InitializeAsync(fixture.Binding(fixture.Invocation()), [.. fixture.PendingHistory(), fixture.ToolEvent(synthetic)]);
        fixture.Factory.Configure = server => fixture.History(server, fixture.Dynamic("inProgress"));

        var recovered = await fixture.RecoverAsync();

        Assert.IsNull(fixture.ReadBinding(recovered.State).Invocations.Single().Result);
        await fixture.AssertBlockedContinuationAsync(recovered, "uncertain outcome");
        Assert.AreEqual(0, fixture.Server.Requests("thread/inject_items").Length);
        Assert.AreEqual(0, fixture.Server.Requests("turn/start").Length);
    }

    [TestMethod]
    public async Task ObservedResultWithoutNativeDelivery_PersistsDeterministicInjectionIntentBeforeSending()
    {
        await using var fixture = new CodexRecoveryFixture();
        var result = CodexBridgeTests.Result("observed delivery recovery");
        await fixture.InitializeAsync(fixture.Binding(fixture.Invocation(result)), fixture.PendingHistory());
        JsonElement? intent = null;
        fixture.Factory.Configure = server =>
        {
            fixture.History(server, fixture.Dynamic("inProgress"));
            server.OnRequest = async (_, frame) =>
            {
                if (frame.GetProperty("method").GetString() != "thread/inject_items") return false;
                var events = await fixture.Store.ReadEventsAsync("session");
                var observed = events.OfType<AgentRawEvent>().Single(item => item.BackendEventType == "local.toolMessage").Raw.Deserialize(AgentJsonSerializerContext.Default.AgentConversationMessage)!.Parts.OfType<AgentMessagePart.ToolResult>().Single();
                Assert.AreEqual(AgentToolResultOrigin.Observed, observed.Result.Origin);
                Assert.AreEqual("observed delivery recovery", observed.Result.Items.OfType<AgentToolResultItem.Text>().Single().Value);
                intent = events.OfType<AgentRawEvent>().Last(item => item.BackendEventType == "codex.ownerCheckpoint").Raw.GetProperty("Binding").GetProperty("Invocations")[0].Clone();
                Assert.IsTrue(intent.Value.GetProperty("RecoveryAttempted").GetBoolean());
                Assert.IsFalse(intent.Value.GetProperty("RecoveryDelivered").GetBoolean());
                Assert.AreEqual(intent.Value.GetProperty("RecoveryItemId").GetString(), frame.GetProperty("params").GetProperty("items")[0].GetProperty("id").GetString());
                return false;
            };
        };

        var recovered = await fixture.RecoverAsync();

        Assert.IsNotNull(intent);
        Assert.IsTrue(fixture.ReadBinding(recovered.State).Invocations.Single().RecoveryDelivered);
        Assert.AreEqual(1, fixture.Server.Requests("thread/inject_items").Length);
        Assert.AreEqual(0, fixture.Server.Requests("turn/start").Length);
        Assert.AreEqual(1, recovered.History.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.toolMessage"));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task LostInjectionAcknowledgement_UsesExactIdentityAndPayloadWithoutSendingAgain(bool matchingPayload)
    {
        await using var fixture = new CodexRecoveryFixture();
        var result = CodexBridgeTests.Result("committed outcome");
        var output = JsonDocument.Parse("""[{"type":"input_text","text":"committed outcome"}]""").RootElement.Clone();
        var invocation = fixture.Invocation(result) with { RecoveryItemId = "stable-recovery-output", RecoveryOutput = output, RecoveryAttempted = true };
        await fixture.InitializeAsync(fixture.Binding(invocation), fixture.PendingHistory());
        fixture.Factory.Configure = server =>
        {
            fixture.History(server, fixture.Dynamic("inProgress"));
            server.NativeItems.Add(ScriptedCodexServer.ItemEntry("turn-1", new JsonObject
            {
                ["type"] = "functionCallOutput", ["id"] = "stable-recovery-output", ["name"] = "call_tool", ["namespace"] = "codealta",
                ["output"] = JsonNode.Parse(matchingPayload ? output.GetRawText() : """[{"type":"input_text","text":"conflicting outcome"}]"""),
            }));
        };

        if (matchingPayload)
        {
            var recovered = await fixture.RecoverAsync();
            Assert.IsTrue(fixture.ReadBinding(recovered.State).Invocations.Single().RecoveryDelivered);
        }
        else await fixture.AssertBlockedContinuationAsync(await fixture.RecoverAsync(), "uncertain");
        Assert.AreEqual(0, fixture.Server.Requests("thread/inject_items").Length);
        Assert.AreEqual(0, fixture.Server.Requests("turn/start").Length);
    }

    [TestMethod]
    public async Task LostInjectionAcknowledgementWithoutNativeProof_DoesNotRepeatTheInjection()
    {
        await using var fixture = new CodexRecoveryFixture();
        var invocation = fixture.Invocation(CodexBridgeTests.Result("observed")) with
        {
            RecoveryItemId = "uncertain-output", RecoveryOutput = JsonDocument.Parse("""[{"type":"input_text","text":"observed"}]""").RootElement.Clone(), RecoveryAttempted = true,
        };
        await fixture.InitializeAsync(fixture.Binding(invocation), fixture.PendingHistory());
        fixture.Factory.Configure = server => fixture.History(server, fixture.Dynamic("inProgress"));

        await fixture.AssertBlockedContinuationAsync(await fixture.RecoverAsync(), "uncertain");

        Assert.AreEqual(0, fixture.Server.Requests("thread/inject_items").Length);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LostSteeringAcknowledgement_MatchesClientIdAndRestoresCanonicalInputExactlyOnce(bool alreadyCanonical)
    {
        await using var fixture = new CodexRecoveryFixture();
        var input = AgentInput.Text("identical accepted text");
        var accepted = new CodexAcceptedInput { ClientMessageId = "steer-receipt", TurnId = "turn-1", Input = input };
        var binding = fixture.Binding() with { AcceptedInputs = [accepted] };
        await fixture.InitializeAsync(binding, alreadyCanonical ? [.. fixture.UserHistory(), fixture.UserEvent(input, "steer-receipt")] : fixture.UserHistory());
        fixture.Factory.Configure = server =>
        {
            fixture.History(server);
            server.NativeItems.Add(ScriptedCodexServer.ItemEntry("turn-1", ScriptedCodexServer.UserMessage("accepted-native", "steer-receipt", "identical accepted text")));
        };

        var recovered = await fixture.RecoverAsync();

        var receipt = fixture.ReadBinding(recovered.State).AcceptedInputs.Single();
        Assert.IsTrue(receipt.Accepted);
        Assert.IsTrue(receipt.Journaled);
        Assert.AreEqual(1, recovered.History.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.userMessage" && item.Raw.TryGetProperty("nativeClientMessageId", out var id) && id.GetString() == "steer-receipt"));
        Assert.AreEqual(0, fixture.Server.Requests("turn/steer").Length);
        Assert.AreEqual(0, fixture.Server.Requests("turn/start").Length);
    }

    [TestMethod]
    public async Task UncertainSteeringText_DoesNotAcknowledgeAnotherClientIdentity()
    {
        await using var fixture = new CodexRecoveryFixture();
        var accepted = new CodexAcceptedInput { ClientMessageId = "expected-client", TurnId = "turn-1", Input = AgentInput.Text("same text") };
        await fixture.InitializeAsync(fixture.Binding() with { AcceptedInputs = [accepted] }, fixture.UserHistory());
        fixture.Factory.Configure = server =>
        {
            fixture.History(server);
            server.NativeItems.Add(ScriptedCodexServer.ItemEntry("turn-1", ScriptedCodexServer.UserMessage("different-native", "different-client", "same text")));
        };

        await fixture.AssertBlockedContinuationAsync(await fixture.RecoverAsync(), "uncertain");

        Assert.AreEqual(0, fixture.Server.Requests("turn/steer").Length);
        Assert.AreEqual(0, fixture.Server.Requests("turn/start").Length);
    }

    [TestMethod]
    [DataRow("thread/turns/list")]
    [DataRow("thread/items/list")]
    public async Task RepeatedNativeHistoryCursor_FailsClosedBeforeReplayingEffects(string method)
    {
        await using var fixture = new CodexRecoveryFixture();
        await fixture.InitializeAsync(fixture.Binding(), fixture.UserHistory());
        fixture.Factory.Configure = server =>
        {
            fixture.History(server);
            server.OnRequest = async (fake, frame) =>
            {
                if (frame.GetProperty("method").GetString() != method) return false;
                await fake.ReplyAsync(frame, new JsonObject { ["data"] = new JsonArray(), ["nextCursor"] = "repeat" });
                return true;
            };
        };

        await Assert.ThrowsAsync<IOException>(() => fixture.RecoverAsync());

        Assert.AreEqual(0, fixture.Server.Requests("turn/start").Length);
        Assert.AreEqual(0, fixture.Server.Requests("thread/inject_items").Length);
    }

    [TestMethod]
    public async Task RewrittenCanonicalHistory_CreatesOneFreshBootstrapBinding()
    {
        await using var fixture = new CodexRecoveryFixture();
        await fixture.InitializeAsync(fixture.Binding(), fixture.UserHistory());
        fixture.Context = fixture.Context with { History = [fixture.UserEvent(AgentInput.Text("rewritten history"))] };

        var recovered = await fixture.RecoverAsync();

        Assert.IsNull(recovered.State.ProviderState);
        Assert.IsNull(recovered.State.ProviderSessionId);
        Assert.AreEqual(0, fixture.Factory.Connections.Count);
        var attachment = fixture.Executor.AttachSession(fixture.Context with { State = recovered.State, History = recovered.History });
        var conversation = AgentSession.ReplayConversation(recovered.History, recovered.State, normalizeMissingResults: false);
        conversation.Add(CodexTurnExecutorTests.Assistant("rewritten answer"));
        conversation.Add(CodexTurnExecutorTests.User("continue"));
        var first = await CodexTurnExecutorTests.ExecuteAsync(fixture.Executor, CodexTurnExecutorTests.Request(conversation) with { State = recovered.State, WorkingDirectory = fixture.Path });
        var input = fixture.Server.Requests("turn/start").Single().GetProperty("params").GetProperty("input");
        Assert.AreEqual(2, input.GetArrayLength());
        StringAssert.Contains(input[0].GetProperty("text").GetString()!, "rewritten history");
        StringAssert.Contains(input[0].GetProperty("text").GetString()!, "rewritten answer");
        Assert.AreEqual("continue", input[1].GetProperty("text").GetString());
        conversation.Add(first.AssistantMessage);
        conversation.Add(CodexTurnExecutorTests.User("next"));

        await CodexTurnExecutorTests.ExecuteAsync(fixture.Executor, CodexTurnExecutorTests.Request(conversation, first));

        Assert.AreEqual(1, fixture.Server.Requests("thread/start").Length);
        Assert.AreEqual(0, fixture.Server.Requests("thread/resume").Length);
        Assert.AreEqual(1, fixture.Server.Requests("turn/start")[1].GetProperty("params").GetProperty("input").GetArrayLength());
        await fixture.Executor.DetachSessionAsync(attachment);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task PersistedDeliveryEvidence_SurvivesNativeHistoryCompaction(bool recoveredDelivery)
    {
        await using var fixture = new CodexRecoveryFixture();
        var invocation = fixture.Invocation(CodexBridgeTests.Result("already delivered")) with
        {
            NativeCompleted = !recoveredDelivery, RecoveryAttempted = recoveredDelivery, RecoveryDelivered = recoveredDelivery,
            RecoveryItemId = recoveredDelivery ? "durable-delivery" : null,
            RecoveryOutput = recoveredDelivery ? JsonDocument.Parse("""[{"type":"input_text","text":"already delivered"}]""").RootElement.Clone() : null,
        };
        await fixture.InitializeAsync(fixture.Binding(invocation), fixture.PendingHistory());
        fixture.Factory.Configure = server => fixture.History(server);

        var recovered = await fixture.RecoverAsync();

        Assert.IsNull(fixture.ReadBinding(recovered.State).RecoveryBlockedReason);
        Assert.AreEqual(0, fixture.Server.Requests("thread/inject_items").Length);
        Assert.AreEqual(1, recovered.History.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.toolMessage"));
    }

    [TestMethod]
    [DataRow(true, "completed", true)]
    [DataRow(false, "completed", false)]
    [DataRow(true, "failed", false)]
    [DataRow(true, "interrupted", false)]
    public async Task CompactionRecovery_ReconcilesSuccessfulItemAndTerminalWithoutRepeating(bool hasCompletedItem, string terminal, bool success)
    {
        await using var fixture = new CodexRecoveryFixture();
        await fixture.InitializeAsync(fixture.Binding() with { CompactionPending = true }, fixture.UserHistory());
        fixture.Factory.Configure = server =>
        {
            fixture.History(server);
            server.NativeTurns[0]["status"] = terminal;
            if (hasCompletedItem) server.NativeItems.Add(ScriptedCodexServer.ItemEntry("turn-1", new JsonObject { ["type"] = "contextCompaction", ["id"] = "compacted" }));
        };

        var recovered = await fixture.RecoverAsync();

        Assert.AreEqual(!success, fixture.ReadBinding(recovered.State).CompactionPending);
        if (success) Assert.IsNull(fixture.ReadBinding(recovered.State).RecoveryBlockedReason);
        else await fixture.AssertBlockedContinuationAsync(recovered, "compaction");
        Assert.AreEqual(0, fixture.Server.Requests("thread/compact/start").Length);
        Assert.AreEqual(0, fixture.Server.Requests("turn/start").Length);
    }
}

internal sealed class CodexRecoveryFixture : IAsyncDisposable
{
    internal string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "codealta-codex-recovery-" + Guid.NewGuid().ToString("N"));
    internal ScriptedCodexFactory Factory { get; } = new();
    internal CodexTurnExecutor Executor { get; }
    internal FileSystemAgentSessionStore Store => new(new(Path));
    internal AgentProviderSessionContext Context { get; set; } = null!;
    internal ScriptedCodexServer Server => Factory.Connections.Last();
    internal AgentMessagePart.ToolCall Call { get; } = new("codex:thread-1:turn-1:host-call", "count", JsonDocument.Parse("{}").RootElement.Clone());
    private AgentRuntime? _runtime;
    private IAgentSession? _session;

    internal CodexRecoveryFixture() => Executor = new(Factory.CreateOptions());
    internal CodexBinding Binding(params CodexInvocation[] invocations) => new()
    {
        ThreadId = "thread-1", TurnId = "turn-1", InstructionsHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(""))), DeveloperInstructions = "",
        HistoryHash = "fixture-history", HistoryMessages = 2, Users = 1, BootstrapAcknowledged = true, Invocations = invocations,
    };
    internal CodexInvocation Invocation(AgentToolResult? result = null) => new()
    {
        CallId = Call.CallId, ThreadId = "thread-1", TurnId = "turn-1", Name = Call.Name, NativeFunction = "call_tool", Arguments = Call.Arguments, Result = result,
        Reply = result is null ? null : new() { Success = result.Success, ContentItems = result.Items.OfType<AgentToolResultItem.Text>().Select(item => (DynamicToolCallOutputContentItem)new DynamicToolCallOutputContentItem.InputTextDynamicToolCallOutputContentItem { Text = item.Value }).ToList() },
    };
    internal IReadOnlyList<AgentEvent> UserHistory() => [UserEvent(AgentInput.Text("original"))];
    internal IReadOnlyList<AgentEvent> PendingHistory() => [.. UserHistory(), Raw("local.assistantMessage", JsonSerializer.SerializeToElement(new AgentConversationMessage(AgentConversationRole.Assistant, [Call]), AgentJsonSerializerContext.Default.AgentConversationMessage))];
    internal AgentRawEvent ToolEvent(AgentToolResult result) => Raw("local.toolMessage", JsonSerializer.SerializeToElement(new AgentConversationMessage(AgentConversationRole.Tool, [new AgentMessagePart.ToolResult(Call.CallId, result)]), AgentJsonSerializerContext.Default.AgentConversationMessage));
    internal AgentRawEvent UserEvent(AgentInput input, string? id = null)
    {
        var value = JsonSerializer.SerializeToNode(input, AgentJsonSerializerContext.Default.AgentInput)!.AsObject();
        if (id is not null) value["nativeClientMessageId"] = id;
        return Raw("local.userMessage", JsonDocument.Parse(value.ToJsonString()).RootElement.Clone());
    }
    private static AgentRawEvent Raw(string type, JsonElement value) => new(new("codex-server"), "session", DateTimeOffset.UtcNow, type, value, new("run"));
    internal JsonObject Dynamic(string status, AgentToolResult? result = null) => new()
    {
        ["type"] = "dynamicToolCall", ["id"] = "host-call", ["namespace"] = "codealta", ["tool"] = "call_tool", ["arguments"] = CodexBridgeTests.Call("count"), ["status"] = status,
        ["success"] = result?.Success, ["contentItems"] = result is null ? null : new JsonArray(result.Items.OfType<AgentToolResultItem.Text>().Select(item => (JsonNode)new JsonObject { ["type"] = "inputText", ["text"] = item.Value }).ToArray()),
    };
    internal void History(ScriptedCodexServer server, params JsonObject[] items)
    {
        server.PageSize = 1;
        var turn = ScriptedCodexServer.Turn("turn-1", "completed");
        turn["itemsView"] = "summary";
        server.NativeTurns.Add(turn);
        server.NativeItems.Add(ScriptedCodexServer.ItemEntry("turn-1", ScriptedCodexServer.UserMessage("original-native", "run", "original")));
        foreach (var item in items) server.NativeItems.Add(ScriptedCodexServer.ItemEntry("turn-1", item));
    }
    internal async Task InitializeAsync(CodexBinding binding, IReadOnlyList<AgentEvent> history)
    {
        Directory.CreateDirectory(Path);
        var provider = CodexTurnExecutorTests.Request([]).Provider;
        var summary = new AgentSessionSummary { SessionId = "session", ProviderId = new("codex-server"), ProtocolFamily = provider.ProtocolFamily, ProviderKey = provider.ProviderKey, ModelId = "test-model", WorkingDirectory = Path, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
        var state = new AgentSessionState { SessionId = "session", ProtocolFamily = provider.ProtocolFamily, ProviderKey = provider.ProviderKey, ProviderSessionId = "thread-1", ProviderState = JsonSerializer.SerializeToElement(binding, CodexRuntimeJsonContext.Default.CodexBinding), UpdatedAt = DateTimeOffset.UtcNow };
        var canonical = AgentSession.ReplayConversation(history, state, normalizeMissingResults: false);
        binding = binding with { HistoryMessages = canonical.Count, HistoryHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", canonical.Select(message => JsonSerializer.Serialize(message, AgentJsonSerializerContext.Default.AgentConversationMessage)))))) };
        state = state with { ProviderState = JsonSerializer.SerializeToElement(binding, CodexRuntimeJsonContext.Default.CodexBinding) };
        await Store.UpsertSessionAsync(summary);
        await Store.UpsertStateAsync(state);
        await Store.AppendEventsAsync(provider.ProtocolFamily, provider.ProviderKey, "session", history);
        Context = new(new("codex-server"), provider, summary, state, history, Store, new() { ProviderKey = provider.ProviderKey, Model = "test-model", WorkingDirectory = Path,
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)) });
    }
    internal Task<AgentProviderRecoveryResult> RecoverAsync() => Executor.RecoverAsync(Context, CancellationToken.None).WithinAsync(TestTime.Seconds(5));
    internal async Task AssertBlockedContinuationAsync(AgentProviderRecoveryResult recovered, string reason)
    {
        StringAssert.Contains(ReadBinding(recovered.State).RecoveryBlockedReason!, reason);
        var context = Context with { State = recovered.State, History = recovered.History };
        var attachment = Executor.AttachSession(context);
        var conversation = AgentSession.ReplayConversation(recovered.History, recovered.State, normalizeMissingResults: false);
        conversation.Add(CodexTurnExecutorTests.User("continue"));
        var request = CodexTurnExecutorTests.Request(conversation) with { State = recovered.State, WorkingDirectory = Path };
        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => CodexTurnExecutorTests.ExecuteAsync(Executor, request));
        StringAssert.Contains(error.Message, reason);
        await Executor.DetachSessionAsync(attachment);
    }
    internal CodexBinding ReadBinding(AgentSessionState state) => state.ProviderState!.Value.Deserialize(CodexRuntimeJsonContext.Default.CodexBinding)!;
    internal async Task<IAgentSession> ResumeCoreAsync()
    {
        _runtime = new(new("codex-server"), "Codex App Server", new() { StateRootPath = Path, Providers = [new() { Provider = Context.Provider, TurnExecutor = Executor }] });
        _session = await _runtime.ResumeSessionAsync("session", new() { WorkingDirectory = Path, OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)), Tools = Context.Options.Tools });
        return _session;
    }
    public async ValueTask DisposeAsync()
    {
        if (_session is not null) await _session.DisposeAsync();
        if (_runtime is not null) await _runtime.DisposeAsync();
        await Executor.DisposeAsync();
        await Factory.DisposeAsync();
        if (Directory.Exists(Path)) Directory.Delete(Path, true);
    }
}
