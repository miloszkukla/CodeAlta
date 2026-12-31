using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Agent.Runtime;

namespace CodeAlta.Agent.Codex.Tests;

[TestClass]
public sealed class CodexPhase3ReviewTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ColdRebind_ApprovalUsesTheNewlyAttachedLiveRun(bool replacedHistory)
    {
        var callbacks = 0;
        JsonElement reply = default;
        await using var factory = new ScriptedCodexFactory();
        factory.Configure = server => server.OnTurn = async (fake, _, turn) =>
        {
            if (factory.Connections.Count > 1) reply = await fake.RequestHostAsync("rebound-approval", "item/commandExecution/requestApproval", Approval(fake.ThreadId, turn));
            await fake.TextTurnAsync(turn, "answer");
        };
        await using var executor = new CodexTurnExecutor(factory.CreateOptions());
        executor.AttachRun(new("session", new("run"), (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)), null));
        var first = await CodexTurnExecutorTests.ExecuteAsync(executor, CodexTurnExecutorTests.Request([CodexTurnExecutorTests.User("initial")]) with { DeveloperInstructions = "initial instructions" });
        await executor.EndRunAsync("session", new("run"));
        executor.AttachRun(new("session", new("rebound-run"), (_, _) => { callbacks++; return Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)); }, null));
        var conversation = replacedHistory ? new[] { CodexTurnExecutorTests.User("replacement"), CodexTurnExecutorTests.Assistant("replacement answer"), CodexTurnExecutorTests.User("continue") }
            : new[] { CodexTurnExecutorTests.User("initial"), first.AssistantMessage, CodexTurnExecutorTests.User("continue") };

        await CodexTurnExecutorTests.ExecuteAsync(executor, CodexTurnExecutorTests.Request(conversation, first) with { RunId = new("rebound-run"), DeveloperInstructions = replacedHistory ? "initial instructions" : "changed instructions" });
        await executor.EndRunAsync("session", new("rebound-run"));

        Assert.AreEqual(1, callbacks, "Cold connection replacement must preserve the new run's live permission handler.");
        Assert.AreEqual("accept", reply.GetProperty("result").GetProperty("decision").GetString());
        Assert.AreEqual(2, factory.Connections.Count);
        Assert.AreEqual(1, factory.Connections[1].Requests(replacedHistory ? "thread/start" : "thread/resume").Length);
        Assert.AreEqual(1, factory.Connections[1].Requests("turn/start").Length);
    }

    [TestMethod]
    public async Task EarlyInitiatedTurn_PreservesPriorTerminalAndDoesNotJoinItsPendingApproval()
    {
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        AgentPermissionRequest? prompt = null;
        await using var fixture = new CodexReviewCoreFixture();
        await fixture.CreateAsync(events =>
        {
            if (!events.OfType<AgentRawEvent>().Any(item => item.BackendEventType == "local.toolMessage")) return Task.CompletedTask;
            blocked.TrySetResult();
            return release.Task;
        }, permission: (request, _) => { prompt = request; return Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)); });
        fixture.Factory.Configure = server => server.OnTurn = async (fake, _, turn) =>
        {
            await fake.ItemAsync("item/started", turn, ScriptedCodexServer.Command("a-tool", "inProgress"));
            await fake.ItemAsync("item/completed", turn, ScriptedCodexServer.Command("a-tool", "completed", "A observed output"));
            await fake.TextTurnAsync(turn, "A final answer");
        };
        var initiated = (IAgentProviderInitiatedRuns)fixture.Session;
        var noticed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = initiated.OnProviderInitiatedRun(() => noticed.TrySetResult());
        var first = fixture.Session.SendAsync(new() { Input = AgentInput.Text("A user input") });
        await blocked.Task.WithinAsync(TestTime.Seconds(5));
        await fixture.Server.StartNativeTurnAsync("turn-B");
        var approval = fixture.Server.RequestHostAsync("early-B-approval", "item/commandExecution/requestApproval", Approval("thread-1", "turn-B"));
        await noticed.Task.WithinAsync(TestTime.Seconds(5));
        release.TrySetResult();
        try
        {
            var firstRun = await first.WithinAsync(TestTime.Seconds(2));
            Assert.IsFalse(approval.IsCompleted, "B's request must await B's own run, without delaying A's cleanup.");
            var history = await fixture.Session.GetHistoryAsync();
            Assert.AreEqual(1, history.OfType<AgentContentCompletedEvent>().Count(item => item.RunId == firstRun && item.Content == "A final answer"));
            var options = initiated.TakeProviderInitiatedRun();
            Assert.IsNotNull(options);
            var second = fixture.Session.SendAsync(options);
            Assert.AreEqual("accept", (await approval).GetProperty("result").GetProperty("decision").GetString());
            await fixture.Server.TextTurnAsync("turn-B", "B final answer");
            var secondRun = await second.WithinAsync(TestTime.Seconds(5));
            Assert.AreNotEqual(firstRun, secondRun);
            Assert.AreEqual(secondRun, prompt!.RunId);
            Assert.AreEqual(1, fixture.Server.Requests("turn/start").Length);
            var finalHistory = await fixture.Session.GetHistoryAsync();
            Assert.AreEqual(1, finalHistory.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.userMessage"));
            Assert.AreEqual(1, finalHistory.OfType<AgentContentCompletedEvent>().Count(item => item.RunId == firstRun && item.Content == "A final answer"));
            Assert.AreEqual(1, finalHistory.OfType<AgentContentCompletedEvent>().Count(item => item.RunId == secondRun && item.Content == "B final answer"));
            var nativeResult = CanonicalResults(finalHistory).Single(result => result.CallId == "codex:thread-1:turn-1:a-tool");
            Assert.AreEqual(AgentToolResultOrigin.Observed, nativeResult.Result.Origin);
            Assert.AreEqual("A observed output", nativeResult.Result.Items.OfType<AgentToolResultItem.Text>().Single().Value);
        }
        finally
        {
            release.TrySetResult();
            if (!first.IsCompleted) fixture.Server.Disconnect();
            try { await first.WithinAsync(TestTime.Seconds(7)); } catch (Exception) { }
        }
    }

    [TestMethod]
    [DataRow("commandExecution", false)]
    [DataRow("commandExecution", true)]
    [DataRow("fileChange", false)]
    [DataRow("fileChange", true)]
    [DataRow("mcpToolCall", false)]
    [DataRow("mcpToolCall", true)]
    public async Task OrdinaryUnobservedNativeOutcome_BlocksRecoveryContinuation(string type, bool absent)
    {
        await using var fixture = new CodexRecoveryFixture();
        var item = Native(type, "inProgress");
        await fixture.InitializeAsync(fixture.Binding(), NativeHistory(fixture, item));
        fixture.Factory.Configure = server =>
        {
            fixture.History(server, absent ? [] : [item]);
            if (!absent) server.NativeItems.Last()["completedAtMs"] = null;
        };

        var recovered = await fixture.RecoverAsync();

        Assert.IsNotNull(fixture.ReadBinding(recovered.State).RecoveryBlockedReason, "An unfinished ordinary native effect cannot become safe continuation.");
        await fixture.AssertBlockedContinuationAsync(recovered, "uncertain");
        Assert.AreEqual(0, fixture.Server.Requests("turn/start").Length);
        Assert.AreEqual(0, fixture.Server.Requests("thread/inject_items").Length);
        Assert.AreEqual(0, CanonicalResults(recovered.History).Count(result => result.Result.Origin == AgentToolResultOrigin.Observed));
    }

    [TestMethod]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task CompletedNativeOutcome_RestoresObservedResultDespiteExistingContentOrSyntheticResult(bool synthetic, bool existingContent)
    {
        await using var fixture = new CodexRecoveryFixture();
        var item = Native("commandExecution", "completed");
        var history = NativeHistory(fixture, item).ToList();
        if (existingContent) history.Add(new AgentContentCompletedEvent(new("codex-server"), "session", DateTimeOffset.UtcNow, new("run"), AgentContentKind.Assistant, NativeCallId, null, "normal native tool content"));
        if (synthetic) history.Add(Message(new(AgentConversationRole.Tool, [new AgentMessagePart.ToolResult(NativeCallId, new(false, [new AgentToolResultItem.Text("synthetic abort")]) { Origin = AgentToolResultOrigin.SyntheticRecovery })])));
        await fixture.InitializeAsync(fixture.Binding(), history);
        fixture.Factory.Configure = server => fixture.History(server, item);

        var recovered = await fixture.RecoverAsync();

        var observed = CanonicalResults(recovered.History).Single(result => result.CallId == NativeCallId && result.Result.Origin == AgentToolResultOrigin.Observed);
        Assert.IsTrue(observed.Result.Success);
        Assert.AreEqual("observed native output", observed.Result.Items.OfType<AgentToolResultItem.Text>().Single().Value);
        Assert.AreEqual(1, AgentSession.ReplayConversation(recovered.History, recovered.State, normalizeMissingResults: false).SelectMany(message => message.Parts).OfType<AgentMessagePart.ToolResult>().Count(result => result.CallId == NativeCallId && result.Result.Origin == AgentToolResultOrigin.Observed));
        Assert.AreEqual(0, fixture.Server.Requests("turn/start").Length);
        Assert.AreEqual(0, fixture.Server.Requests("thread/inject_items").Length);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CompletedNativeResultDisplay_DoesNotSuppressMissingCanonicalObservedRecovery(bool synthetic)
    {
        await using var fixture = new CodexRecoveryFixture();
        var item = Native("commandExecution", "completed");
        var history = NativeHistory(fixture, item).ToList();
        history.Add(new AgentContentCompletedEvent(new("codex-server"), "session", DateTimeOffset.UtcNow, new("run"), AgentContentKind.ToolOutput, NativeCallId + ":result", NativeCallId, "previous result display"));
        if (synthetic) history.Add(Message(new(AgentConversationRole.Tool, [new AgentMessagePart.ToolResult(NativeCallId, new(false, [new AgentToolResultItem.Text("synthetic abort")]) { Origin = AgentToolResultOrigin.SyntheticRecovery })])));
        await fixture.InitializeAsync(fixture.Binding(), history);
        fixture.Factory.Configure = server => fixture.History(server, item);

        var recovered = await fixture.RecoverAsync();

        var observed = CanonicalResults(recovered.History).Single(result => result.CallId == NativeCallId && result.Result.Origin == AgentToolResultOrigin.Observed);
        Assert.IsTrue(observed.Result.Success);
        Assert.AreEqual("observed native output", observed.Result.Items.OfType<AgentToolResultItem.Text>().Single().Value);
        Assert.IsNull(fixture.ReadBinding(recovered.State).RecoveryBlockedReason);
        var display = recovered.History.OfType<AgentContentCompletedEvent>().Single(item => item.ContentId == NativeCallId + ":result");
        Assert.AreEqual("previous result display", display.Content);
        Assert.AreEqual(NativeCallId, display.ParentActivityId);
        Assert.AreEqual(0, fixture.Server.Requests("turn/start").Length);
        Assert.AreEqual(0, fixture.Server.Requests("thread/inject_items").Length);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task UnfinishedNativeHistoryWithoutCanonicalCall_BlocksContinuation(bool callDisplayExists)
    {
        await using var fixture = new CodexRecoveryFixture();
        var history = fixture.UserHistory().ToList();
        if (callDisplayExists) history.Add(new AgentContentCompletedEvent(new("codex-server"), "session", DateTimeOffset.UtcNow, new("run"), AgentContentKind.Assistant, NativeCallId, null, "previous call display"));
        await fixture.InitializeAsync(fixture.Binding(), history);
        fixture.Factory.Configure = server =>
        {
            fixture.History(server, Native("commandExecution", "inProgress"));
            server.NativeItems.Last()["completedAtMs"] = null;
        };

        var recovered = await fixture.RecoverAsync();

        await fixture.AssertBlockedContinuationAsync(recovered, "uncertain");
        var calls = AgentSession.ReplayConversation(recovered.History, recovered.State, normalizeMissingResults: false).SelectMany(message => message.Parts).OfType<AgentMessagePart.ToolCall>().ToArray();
        Assert.AreEqual(NativeCallId, calls.Single().CallId);
        Assert.AreEqual("codex_native", calls.Single().Name);
        Assert.AreEqual(0, CanonicalResults(recovered.History).Count(result => result.Result.Origin == AgentToolResultOrigin.Observed));
        Assert.AreEqual(0, fixture.Server.Requests("turn/start").Length);
        Assert.AreEqual(0, fixture.Server.Requests("thread/inject_items").Length);
    }

    [TestMethod]
    public async Task CompletedEarlyInitiatedTurn_PreservesItsOutputBehindThePriorDelayedTerminal()
    {
        var toolJournalBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseToolJournal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var terminalQuery = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayTerminal = false;
        var queryCaptured = false;
        await using var fixture = new CodexReviewCoreFixture();
        await fixture.CreateAsync(events =>
        {
            if (!events.OfType<AgentRawEvent>().Any(item => item.BackendEventType == "local.toolMessage")) return Task.CompletedTask;
            toolJournalBlocked.TrySetResult();
            return releaseToolJournal.Task;
        });
        fixture.Factory.Configure = server =>
        {
            server.OnRequest = (_, frame) =>
            {
                if (!delayTerminal || queryCaptured || frame.GetProperty("method").GetString() != "thread/backgroundTerminals/list") return Task.FromResult(false);
                queryCaptured = true;
                terminalQuery.TrySetResult(frame);
                return Task.FromResult(true);
            };
            server.OnTurn = async (fake, _, turn) =>
            {
                await fake.ItemAsync("item/started", turn, ScriptedCodexServer.Command("a-tool", "inProgress"));
                delayTerminal = true;
                await fake.TextTurnAsync(turn, "A delayed final answer");
            };
        };
        var initiated = (IAgentProviderInitiatedRuns)fixture.Session;
        var noticed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = initiated.OnProviderInitiatedRun(() => noticed.TrySetResult());
        var first = fixture.Session.SendAsync(new() { Input = AgentInput.Text("A user input") });
        var query = await terminalQuery.Task.WithinAsync(TestTime.Seconds(5));
        Task<AgentRunId>? second = null;
        try
        {
            await fixture.Server.StartNativeTurnAsync("turn-B");
            await fixture.Server.TextTurnAsync("turn-B", "B already completed answer");
            await fixture.Server.ItemAsync("item/completed", "turn-1", ScriptedCodexServer.Command("a-tool", "completed", "A observed output"));
            await toolJournalBlocked.Task.WithinAsync(TestTime.Seconds(5));
            await noticed.Task.WithinAsync(TestTime.Seconds(5));
            await fixture.Server.ReplyAsync(query, new JsonObject { ["data"] = new JsonArray(), ["nextCursor"] = null });
            releaseToolJournal.TrySetResult();
            var firstRun = await first.WithinAsync(TestTime.Seconds(2));
            var options = initiated.TakeProviderInitiatedRun();
            Assert.IsNotNull(options);
            second = fixture.Session.SendAsync(options);
            var secondRun = await second.WithinAsync(TestTime.Seconds(2));

            Assert.AreNotEqual(firstRun, secondRun);
            var history = await fixture.Session.GetHistoryAsync();
            Assert.AreEqual(1, history.OfType<AgentContentCompletedEvent>().Count(item => item.RunId == firstRun && item.Content == "A delayed final answer"));
            Assert.AreEqual(1, history.OfType<AgentContentCompletedEvent>().Count(item => item.RunId == secondRun && item.Content == "B already completed answer"));
            Assert.AreEqual(AgentToolResultOrigin.Observed, CanonicalResults(history).Single(result => result.CallId == "codex:thread-1:turn-1:a-tool").Result.Origin);
            Assert.AreEqual(1, fixture.Server.Requests("turn/start").Length);
            Assert.AreEqual(1, history.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.userMessage"));
        }
        finally
        {
            releaseToolJournal.TrySetResult();
            if (!first.IsCompleted || second is { IsCompleted: false }) fixture.Server.Disconnect();
            try { await first.WithinAsync(TestTime.Seconds(7)); } catch (Exception) { }
            if (second is not null) { try { await second.WithinAsync(TestTime.Seconds(7)); } catch (Exception) { } }
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task BackgroundCompletionDuringAssistantAppend_NeverCheckpointsTheFutureConversation(bool failAppend)
    {
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool IsFuture(IReadOnlyList<AgentEvent> events) => events.OfType<AgentRawEvent>().Any(item => item.BackendEventType == "local.assistantMessage" && item.Raw.GetRawText().Contains("future assistant answer", StringComparison.Ordinal));
        await using var fixture = new CodexReviewCoreFixture();
        await fixture.CreateAsync(events =>
        {
            if (!IsFuture(events)) return Task.CompletedTask;
            blocked.TrySetResult();
            return release.Task;
        }, events => failAppend && IsFuture(events));
        fixture.Factory.Configure = server => server.OnTurn = async (fake, _, turn) =>
        {
            if (turn == "turn-1")
            {
                var command = ScriptedCodexServer.Command("old-background", "inProgress");
                command["processId"] = "old-process";
                await fake.ItemAsync("item/started", turn, command);
                fake.BackgroundTerminals.Add(ScriptedCodexServer.Background("old-process", "old-background"));
                await fake.TextTurnAsync(turn, "background started");
            }
            else await fake.TextTurnAsync(turn, "future assistant answer");
        };
        await fixture.Session.SendAsync(new() { Input = AgentInput.Text("start background") }).WithinAsync(TestTime.Seconds(5));
        var sending = fixture.Session.SendAsync(new() { Input = AgentInput.Text("second request") });
        await blocked.Task.WithinAsync(TestTime.Seconds(5));
        IReadOnlyList<AgentEvent> checkpointed;
        try
        {
            var final = ScriptedCodexServer.Command("old-background", "completed", "old observed final");
            final["processId"] = "old-process";
            await fixture.Server.ItemAsync("item/completed", "turn-1", final);
            fixture.Server.BackgroundTerminals.Clear();
            checkpointed = await WaitForAsync(fixture.Store, history => history.OfType<AgentRawEvent>().Any(item => item.BackendEventType == "codex.ownerCheckpoint" && item.Raw.GetProperty("Binding").GetProperty("RetainedCommands").EnumerateArray().Any(command => command.GetProperty("FinalObserved").GetBoolean())));
        }
        finally { release.TrySetResult(); }
        if (failAppend) await Assert.ThrowsExactlyAsync<IOException>(() => sending.WithinAsync(TestTime.Seconds(5)));
        else await sending.WithinAsync(TestTime.Seconds(5));
        var state = (await fixture.Store.GetStateAsync("session"))!;
        var history = await fixture.Store.ReadEventsAsync("session");
        var context = fixture.Context with { State = state, History = history };
        fixture.Factory.Configure = server =>
        {
            var turn = ScriptedCodexServer.Turn("turn-1", "completed");
            turn["itemsView"] = "summary";
            server.NativeTurns.Add(turn);
            var final = ScriptedCodexServer.Command("old-background", "completed", "old observed final");
            final["processId"] = "old-process";
            server.NativeItems.Add(ScriptedCodexServer.ItemEntry("turn-1", final));
        };
        await using var fresh = new CodexTurnExecutor(fixture.Factory.CreateOptions());

        var recovered = await fresh.RecoverAsync(context, CancellationToken.None).WithinAsync(TestTime.Seconds(5));

        var canonical = AgentSession.ReplayConversation(checkpointed, state, normalizeMissingResults: false);
        var last = checkpointed.OfType<AgentRawEvent>().Last(item => item.BackendEventType == "codex.ownerCheckpoint").Raw.GetProperty("Binding");
        Assert.IsTrue(last.GetProperty("HistoryMessages").GetInt32() <= canonical.Count, "A durable owner checkpoint included an assistant message whose canonical append was still blocked.");
        Assert.IsNotNull(recovered.State.ProviderState, "Fresh recovery must preserve the owned binding after a failed canonical append.");
        Assert.AreEqual("thread-1", recovered.State.ProviderSessionId);
        Assert.AreEqual(0, fixture.Factory.Connections.Sum(server => server.Requests("thread/inject_items").Length));
        Assert.AreEqual(2, fixture.Factory.Connections.Sum(server => server.Requests("turn/start").Length));
    }

    [TestMethod]
    public async Task FinalOperationLeaseRelease_RetriesAutomaticDetachedOwnerRetirement()
    {
        await using var fixture = new CodexRecoveryFixture();
        await fixture.InitializeAsync(fixture.Binding(), fixture.UserHistory());
        fixture.Factory.Configure = server => server.BackgroundTerminals.Add(ScriptedCodexServer.Background("retained-process"));
        var context = fixture.Context with { State = fixture.Context.State with { ProviderSessionId = null, ProviderState = null } };
        var attachment = (CodexAttachment)fixture.Executor.AttachSession(context);
        await CodexTurnExecutorTests.ExecuteAsync(fixture.Executor, CodexTurnExecutorTests.Request([CodexTurnExecutorTests.User("initial")]) with { State = context.State });
        var operation = attachment.Owner.Leases.Acquire(CodexOwnerLeases.Kind.Operation);
        var attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retire = attachment.Owner.Retire!;
        attachment.Owner.Retire = async owner => { await retire(owner); attempted.TrySetResult(); };
        await fixture.Executor.DetachSessionAsync(attachment);
        fixture.Server.BackgroundTerminals.Clear();
        await attempted.Task.WithinAsync(TestTime.Seconds(4));
        await fixture.Server.Client.AccountReadAsync(new());

        operation.Dispose();
        await attachment.Owner.Retirement.WithinAsync(TestTime.Seconds(3));

        await Assert.ThrowsAsync<IOException>(() => fixture.Server.Client.AccountReadAsync(new()));
        Assert.ThrowsExactly<ObjectDisposedException>(() => attachment.Owner.Leases.Acquire(CodexOwnerLeases.Kind.Operation));
        Assert.AreEqual(1, fixture.Server.Requests("turn/start").Length);
    }

    private const string NativeCallId = "codex:thread-1:turn-1:native";
    private static JsonObject Approval(string thread, string turn) => new() { ["threadId"] = thread, ["turnId"] = turn, ["itemId"] = "approval", ["startedAtMs"] = 100L, ["command"] = "echo approved", ["cwd"] = "/workspace" };
    private static JsonObject Native(string type, string status) => type switch
    {
        "commandExecution" => ScriptedCodexServer.Command("native", status, "observed native output"),
        "fileChange" => new() { ["type"] = type, ["id"] = "native", ["status"] = status, ["changes"] = new JsonArray() },
        _ => new() { ["type"] = type, ["id"] = "native", ["status"] = status, ["server"] = "native-server", ["tool"] = "native-tool", ["arguments"] = new JsonObject(), ["result"] = null },
    };
    private static IReadOnlyList<AgentEvent> NativeHistory(CodexRecoveryFixture fixture, JsonObject item)
        => [.. fixture.UserHistory(), Message(new(AgentConversationRole.Assistant, [new AgentMessagePart.ToolCall(NativeCallId, "codex_native", JsonDocument.Parse(item.ToJsonString()).RootElement.Clone())]))];
    private static AgentRawEvent Message(AgentConversationMessage message)
        => new(new("codex-server"), "session", DateTimeOffset.UtcNow, message.Role == AgentConversationRole.Tool ? "local.toolMessage" : "local.assistantMessage", JsonSerializer.SerializeToElement(message, AgentJsonSerializerContext.Default.AgentConversationMessage));
    private static IEnumerable<AgentMessagePart.ToolResult> CanonicalResults(IReadOnlyList<AgentEvent> history)
        => history.OfType<AgentRawEvent>().Where(item => item.BackendEventType == "local.toolMessage").SelectMany(item => item.Raw.Deserialize(AgentJsonSerializerContext.Default.AgentConversationMessage)!.Parts.OfType<AgentMessagePart.ToolResult>());
    private static async Task<IReadOnlyList<AgentEvent>> WaitForAsync(FileSystemAgentSessionStore store, Func<IReadOnlyList<AgentEvent>, bool> ready)
    {
        using var deadline = new CancellationTokenSource(TestTime.Seconds(5));
        while (true)
        {
            var history = await store.ReadEventsAsync("session", deadline.Token);
            if (ready(history)) return history;
            await Task.Delay(1, deadline.Token);
        }
    }
}

internal sealed class CodexReviewCoreFixture : IAsyncDisposable
{
    internal string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "codealta-codex-review-" + Guid.NewGuid().ToString("N"));
    internal ScriptedCodexFactory Factory { get; } = new();
    internal FileSystemAgentSessionStore Store => new(new(Path));
    internal CodexTurnExecutor Executor { get; private set; } = null!;
    internal AgentSession Session { get; private set; } = null!;
    internal ScriptedCodexServer Server => Factory.Connections.Last();
    internal AgentProviderSessionContext Context { get; private set; } = null!;
    internal async Task CreateAsync(Func<IReadOnlyList<AgentEvent>, Task>? before = null, Func<IReadOnlyList<AgentEvent>, bool>? fail = null, AgentPermissionRequestHandler? permission = null, Func<AgentSessionState, Task>? beforeState = null, AgentNativeChildHost? nativeChildren = null, IReadOnlyList<AgentToolDefinition>? tools = null, TimeSpan? controlTimeout = null, AgentSecretMasker? secretMasker = null)
    {
        Directory.CreateDirectory(Path);
        Executor = new(Factory.CreateOptions(controlTimeout: controlTimeout ?? TestTime.Seconds(5)));
        var provider = CodexTurnExecutorTests.Request([]).Provider;
        var summary = new AgentSessionSummary { SessionId = "session", ProviderId = new("codex-server"), ProtocolFamily = provider.ProtocolFamily, ProviderKey = provider.ProviderKey, ModelId = "test-model", WorkingDirectory = Path, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
        var state = new AgentSessionState { SessionId = "session", ProtocolFamily = provider.ProtocolFamily, ProviderKey = provider.ProviderKey, UpdatedAt = DateTimeOffset.UtcNow };
        var options = new AgentSessionCreateOptions { ProviderKey = provider.ProviderKey, Model = "test-model", WorkingDirectory = Path, OnPermissionRequest = permission ?? (static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce))), NativeChildren = nativeChildren, Tools = tools };
        var store = new FaultingCodexJournalStore(Store) { BeforeAppend = before, FailAppend = fail, BeforeState = beforeState };
        await Store.UpsertSessionAsync(summary);
        await Store.UpsertStateAsync(state);
        Context = new(new("codex-server"), provider, summary, state, [], Store, options);
        Session = new(new("codex-server"), provider, summary, state, [], store, Executor, options,
            allowProviderContinuation: false, cachedModels: null, earlierHistory: null, secretMasker: secretMasker);
    }
    public async ValueTask DisposeAsync()
    {
        if (Session is not null) await Session.DisposeAsync();
        if (Executor is not null) await Executor.DisposeAsync();
        await Factory.DisposeAsync();
        if (Directory.Exists(Path)) Directory.Delete(Path, true);
    }
}
