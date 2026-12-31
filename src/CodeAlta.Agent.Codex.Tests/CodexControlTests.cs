using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Agent.Runtime;

namespace CodeAlta.Agent.Codex.Tests;

[TestClass]
public sealed class CodexControlTests
{
    [TestMethod]
    public async Task NativeCompaction_DoesNotDiscardRequestedInstructionsOrAlterTheThread()
    {
        await using var fixture = new CodexAcceptanceFixture();
        await fixture.CreateSessionAsync();
        await fixture.Session!.SendAsync(new() { Input = AgentInput.Text("initial") });
        var outcome = await ((IAgentCompactionOutcomeProvider)fixture.Session)
            .CompactWithOutcomeAsync(new AgentCompactionOptions { Instructions = "Keep the worktree history." })
            .WithinAsync(TestTime.Seconds(5));

        Assert.IsNotNull(outcome);
        Assert.IsFalse(outcome.Success);
        StringAssert.Contains(outcome.Message, "instructions");
        Assert.IsEmpty(fixture.Server.Requests("thread/compact/start"));
        Assert.IsEmpty(fixture.Server.Requests("thread/inject_items"));
        await fixture.Session.SendAsync(new() { Input = AgentInput.Text("continue") });
        Assert.AreEqual(1, fixture.Factory.Connections.Count);
        Assert.AreEqual(2, fixture.Server.Requests("turn/start").Length);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CoreSteering_IdenticalInputsHaveDistinctDurableIdsAndAreSentOnlyOnce(bool concurrent)
    {
        await using var fixture = new CodexAcceptanceFixture();
        var intents = new List<JsonElement>();
        fixture.Factory.Configure = server =>
        {
            server.OnTurn = (fake, _, turn) => turn == "turn-1" ? fake.ItemAsync("item/started", turn, ScriptedCodexServer.Command("pending", "inProgress")) : fake.TextTurnAsync(turn, "next answer");
            server.OnRequest = async (_, frame) =>
            {
                if (frame.GetProperty("method").GetString() == "turn/steer")
                {
                    var state = await fixture.Store.GetStateAsync(fixture.Session!.SessionId);
                    var id = frame.GetProperty("params").GetProperty("clientUserMessageId").GetString();
                    var intent = state!.ProviderState!.Value.GetProperty("AcceptedInputs").EnumerateArray().Single(input => input.GetProperty("ClientMessageId").GetString() == id);
                    Assert.IsFalse(intent.GetProperty("Accepted").GetBoolean());
                    intents.Add(intent.Clone());
                }
                return false;
            };
        };
        await fixture.CreateSessionAsync();
        var started = fixture.WaitForNativeToolAsync();
        var sending = fixture.Session!.SendAsync(new() { Input = AgentInput.Text("initial") });
        var run = await started;

        var firstTask = fixture.Session.SteerAsync(new() { Input = AgentInput.Text("same"), ExpectedRunId = run, ExpectedTurnId = "turn-1" });
        if (!concurrent) await firstTask;
        var secondTask = fixture.Session.SteerAsync(new() { Input = AgentInput.Text("same"), ExpectedRunId = run, ExpectedTurnId = "turn-1" });
        var first = await firstTask;
        var second = await secondTask;

        Assert.AreEqual(run, first);
        Assert.AreEqual(run, second);
        var steers = fixture.Server.Requests("turn/steer");
        Assert.AreEqual(2, steers.Length);
        var ids = steers.Select(frame => frame.GetProperty("params").GetProperty("clientUserMessageId").GetString()!).ToArray();
        Assert.AreEqual(2, ids.Distinct(StringComparer.Ordinal).Count());
        Assert.AreEqual(2, intents.Count);
        Assert.IsTrue(steers.All(frame => frame.GetProperty("params").GetProperty("expectedTurnId").GetString() == "turn-1"));
        await fixture.CompletePendingTurnAsync();
        await sending.WithinAsync(TestTime.Seconds(5));
        var accepted = (await fixture.Store.GetStateAsync(fixture.Session.SessionId))!.ProviderState!.Value.GetProperty("AcceptedInputs").EnumerateArray().ToArray();
        Assert.AreEqual(2, accepted.Length);
        Assert.IsTrue(accepted.All(input => input.GetProperty("Accepted").GetBoolean() && input.GetProperty("Journaled").GetBoolean()));
        var history = await fixture.Session.GetHistoryAsync();
        var canonicalIds = history.OfType<AgentRawEvent>().Where(item => item.BackendEventType == "local.userMessage" && item.Raw.TryGetProperty("nativeClientMessageId", out var id) && ids.Contains(id.GetString(), StringComparer.Ordinal))
            .Select(item => item.Raw.GetProperty("nativeClientMessageId").GetString()).ToArray();
        CollectionAssert.AreEquivalent(ids, canonicalIds);

        await fixture.Session.SendAsync(new() { Input = AgentInput.Text("next") }).WithinAsync(TestTime.Seconds(5));

        var next = fixture.Server.Requests("turn/start")[1].GetProperty("params").GetProperty("input");
        Assert.AreEqual(1, next.GetArrayLength());
        Assert.AreEqual("next", next[0].GetProperty("text").GetString());
        Assert.AreEqual(2, fixture.Server.Requests("turn/steer").Length);
    }

    [TestMethod]
    [DataRow(false, "pdf", "application/pdf")]
    [DataRow(false, "mp3", "audio/mpeg")]
    [DataRow(true, "pdf", "application/pdf")]
    [DataRow(true, "mp3", "audio/mpeg")]
    public async Task CoreSteering_ResolvesFileAttachmentsLikeSendAndJournalsTheOriginalInput(bool attachedCopy, string extension, string mediaType)
    {
        await using var fixture = new CodexAcceptanceFixture();
        fixture.Factory.Configure = server => server.OnTurn = (fake, _, turn) => turn == "turn-1"
            ? fake.ItemAsync("item/started", turn, ScriptedCodexServer.Command("pending", "inProgress"))
            : fake.TextTurnAsync(turn, "next answer");
        await fixture.CreateSessionAsync();
        var directory = attachedCopy ? Directory.CreateDirectory(Path.Combine(fixture.Path, "session.attachments")).FullName : fixture.Path;
        var name = "example." + extension;
        var path = Path.Combine(directory, name);
        await File.WriteAllTextAsync(path, "attachment");
        if (extension == "pdf") await File.WriteAllTextAsync(AgentAttachedFiles.ConvertedPath(path), "converted PDF");
        AgentInputItem file = attachedCopy ? new AgentInputItem.LocalFile(path, name, mediaType) : new AgentInputItem.File(path, name);
        var prompt = new AgentInput([new AgentInputItem.Text("Consider this"), file]);
        var started = fixture.WaitForNativeToolAsync();
        var sending = fixture.Session!.SendAsync(new() { Input = prompt });
        var run = await started;
        try
        {
            await fixture.Session.SteerAsync(new() { Input = prompt, ExpectedRunId = run, ExpectedTurnId = "turn-1" }).WithinAsync(TestTime.Seconds(5));
        }
        finally
        {
            await fixture.CompletePendingTurnAsync();
            await sending.WithinAsync(TestTime.Seconds(5));
        }

        var start = fixture.Server.Requests("turn/start").Single().GetProperty("params").GetProperty("input");
        var steer = fixture.Server.Requests("turn/steer").Single().GetProperty("params").GetProperty("input");
        Assert.IsTrue(JsonElement.DeepEquals(start, steer));
        var text = steer.EnumerateArray().Last().GetProperty("text").GetString();
        if (attachedCopy && extension == "pdf") StringAssert.Contains(text, "converted PDF");
        else StringAssert.StartsWith(text, $"File: {path}");
        var history = await fixture.Session.GetHistoryAsync();
        var journaled = history.OfType<AgentRawEvent>().Single(raw => raw.BackendEventType == "local.userMessage" && raw.Raw.TryGetProperty("nativeClientMessageId", out _));
        Assert.IsTrue(JsonElement.DeepEquals(AgentSession.SerializeAgentInput(prompt).GetProperty("items"), journaled.Raw.GetProperty("items")));

        await fixture.Session.SendAsync(new() { Input = AgentInput.Text("next") }).WithinAsync(TestTime.Seconds(5));
        var next = fixture.Server.Requests("turn/start")[1].GetProperty("params").GetProperty("input");
        Assert.AreEqual("next", next.EnumerateArray().Single().GetProperty("text").GetString());
    }

    [TestMethod]
    public async Task CoreSteering_StaleRunAndTurnTargetsProduceNoNativeEffects()
    {
        await using var fixture = new CodexAcceptanceFixture();
        fixture.Factory.Configure = server => server.OnTurn = (fake, _, turn) => fake.ItemAsync("item/started", turn, ScriptedCodexServer.Command("pending", "inProgress"));
        await fixture.CreateSessionAsync();
        var started = fixture.WaitForNativeToolAsync();
        var sending = fixture.Session!.SendAsync(new() { Input = AgentInput.Text("initial") });
        var run = await started;

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => fixture.Session.SteerAsync(new() { Input = AgentInput.Text("stale run"), ExpectedRunId = new("foreign"), ExpectedTurnId = "turn-1" }));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => fixture.Session.SteerAsync(new() { Input = AgentInput.Text("stale turn"), ExpectedRunId = run, ExpectedTurnId = "foreign-turn" }));

        Assert.AreEqual(0, fixture.Server.Requests("turn/steer").Length);
        await fixture.CompletePendingTurnAsync();
        await sending.WithinAsync(TestTime.Seconds(5));
    }

    [TestMethod]
    public async Task ExplicitAbort_InterruptsTheOwnedTurnAndJoinsPendingExecution()
    {
        await using var fixture = new CodexAcceptanceFixture();
        fixture.Factory.Configure = server => server.OnTurn = (fake, _, turn) => fake.ItemAsync("item/started", turn, ScriptedCodexServer.Command("pending", "inProgress"));
        await fixture.CreateSessionAsync();
        var started = fixture.WaitForNativeToolAsync();
        var sending = fixture.Session!.SendAsync(new() { Input = AgentInput.Text("initial") });
        await started;

        await fixture.Session.AbortAsync().WithinAsync(TestTime.Seconds(5));

        await Assert.ThrowsAsync<OperationCanceledException>(() => sending.WithinAsync(TestTime.Seconds(5)));
        var interrupt = fixture.Server.Requests("turn/interrupt").Single().GetProperty("params");
        Assert.AreEqual("thread-1", interrupt.GetProperty("threadId").GetString());
        Assert.AreEqual("turn-1", interrupt.GetProperty("turnId").GetString());
        await Assert.ThrowsAsync<IOException>(() => fixture.Server.Client.AccountReadAsync(new()));
    }

    [TestMethod]
    public async Task SteeringIntentPersistenceFailure_PreventsNativeAdmission()
    {
        await using var fixture = new BridgeFailureFixture();
        await fixture.StartAsync();
        fixture.FailCommit = state => state.GetProperty("AcceptedInputs").GetArrayLength() != 0;

        var error = await Assert.ThrowsExactlyAsync<IOException>(() => fixture.Executor.SteerAsync("session", new("run"), new()
        {
            Input = AgentInput.Text("never admitted"), ExpectedRunId = new("run"), ExpectedTurnId = "turn-1",
        }, CancellationToken.None));

        Assert.AreEqual("Scripted durable commit failed.", error.Message);
        Assert.AreEqual(0, fixture.Server.Requests("turn/steer").Length);
        Assert.AreEqual(0, fixture.Executions);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task UncertainSteeringAcknowledgement_PreservesIntentWithoutAutomaticRetry(bool wrongTurn)
    {
        await using var fixture = new BridgeFailureFixture();
        await fixture.StartAsync();
        fixture.Server.OnRequest = async (fake, frame) =>
        {
            if (frame.GetProperty("method").GetString() != "turn/steer") return false;
            if (wrongTurn) await fake.ReplyAsync(frame, new JsonObject { ["turnId"] = "foreign-turn" });
            else fake.Disconnect();
            return true;
        };

        await Assert.ThrowsAsync<IOException>(() => fixture.Executor.SteerAsync("session", new("run"), new()
        {
            Input = AgentInput.Text("accepted maybe"), ExpectedRunId = new("run"), ExpectedTurnId = "turn-1",
        }, CancellationToken.None));

        var request = fixture.Server.Requests("turn/steer").Single().GetProperty("params");
        var intent = fixture.Committed!.Value.GetProperty("AcceptedInputs")[0];
        Assert.AreEqual(request.GetProperty("clientUserMessageId").GetString(), intent.GetProperty("ClientMessageId").GetString());
        Assert.IsFalse(intent.GetProperty("Accepted").GetBoolean());
        Assert.IsFalse(intent.GetProperty("Journaled").GetBoolean());
        Assert.AreEqual(1, fixture.Factory.Connections.Count);
        Assert.AreEqual(0, fixture.Executions);
    }

    [TestMethod]
    public async Task AbortRacingQueuedSteering_PreventsItsNativeFrameAndCanonicalAcceptance()
    {
        await using var fixture = new CodexAcceptanceFixture();
        fixture.Factory.Configure = server => server.OnTurn = (fake, _, turn) => fake.ItemAsync("item/started", turn, ScriptedCodexServer.Command("pending", "inProgress"));
        await fixture.CreateSessionAsync();
        var started = fixture.WaitForNativeToolAsync();
        var sending = fixture.Session!.SendAsync(new() { Input = AgentInput.Text("initial") });
        var run = await started;
        var block = fixture.Server.BlockNextClientWrite("account/read");
        var blocker = fixture.Server.Client.AccountReadAsync(new());
        await block.Entered.Task.WithinAsync(TestTime.Seconds(5));
        var steering = fixture.Session.SteerAsync(new() { Input = AgentInput.Text("canceled steer"), ExpectedRunId = run, ExpectedTurnId = "turn-1" });
        using var wait = new CancellationTokenSource(TestTime.Seconds(5));
        while ((await fixture.Store.GetStateAsync(fixture.Session.SessionId))!.ProviderState!.Value.GetProperty("AcceptedInputs").GetArrayLength() == 0) await Task.Delay(1, wait.Token);

        try { await fixture.Session.AbortAsync().WithinAsync(TestTime.Seconds(5)); }
        finally { block.Release.TrySetResult(); }

        try { await blocker; }
        catch (IOException) { }
        await Assert.ThrowsAsync<OperationCanceledException>(() => steering);
        await Assert.ThrowsAsync<OperationCanceledException>(() => sending);
        Assert.AreEqual(0, fixture.Server.Requests("turn/steer").Length);
        Assert.IsFalse((await fixture.Session.GetHistoryAsync()).OfType<AgentRawEvent>().Any(item => item.BackendEventType == "local.userMessage" && item.Raw.TryGetProperty("nativeClientMessageId", out _)));
    }

    [TestMethod]
    [DataRow("completed", "completed", true)]
    [DataRow("absent", "completed", false)]
    [DataRow("started", "completed", false)]
    [DataRow("completed", "failed", false)]
    [DataRow("completed", "interrupted", false)]
    public async Task NativeCompaction_RequiresCompletedContextItemAndSuccessfulTerminal(string itemState, string terminal, bool expectedSuccess)
    {
        await using var fixture = new CodexAcceptanceFixture();
        fixture.Factory.Configure = server => server.OnCompact = async (fake, _) =>
        {
            await fake.StartNativeTurnAsync("compact-turn");
            if (itemState != "absent") await fake.ItemAsync(itemState == "completed" ? "item/completed" : "item/started", "compact-turn", new JsonObject { ["type"] = "contextCompaction", ["id"] = "compacted" });
            await fake.CompleteAsync("compact-turn", terminal, terminal == "failed" ? "compaction failed" : null);
        };
        await fixture.CreateSessionAsync();
        await fixture.Session!.SendAsync(new() { Input = AgentInput.Text("initial") });

        var outcome = await ((IAgentCompactionOutcomeProvider)fixture.Session).CompactWithOutcomeAsync().WithinAsync(TestTime.Seconds(5));

        Assert.IsNotNull(outcome);
        Assert.AreEqual(expectedSuccess, outcome.Success);
        Assert.AreEqual(1, fixture.Server.Requests("thread/compact/start").Length);
        Assert.AreEqual(1, fixture.Server.Requests("turn/start").Length);
        if (expectedSuccess)
        {
            await fixture.Session.SendAsync(new() { Input = AgentInput.Text("continue") });
            Assert.AreEqual(1, fixture.Factory.Connections.Count);
            Assert.AreEqual(2, fixture.Server.Requests("turn/start").Length);
        }
    }

    [TestMethod]
    public async Task ProviderInitiatedTurn_AddsNoSyntheticNativeOrCanonicalUserPrompt()
    {
        await using var fixture = new CodexAcceptanceFixture();
        await fixture.CreateSessionAsync();
        await fixture.Session!.SendAsync(new() { Input = AgentInput.Text("initial") });
        var initiated = (IAgentProviderInitiatedRuns)fixture.Session;
        var notified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = initiated.OnProviderInitiatedRun(() => notified.TrySetResult());

        await fixture.Server.StartNativeTurnAsync("native-initiated");
        await fixture.Server.TextTurnAsync("native-initiated", "unsolicited answer");
        await notified.Task.WithinAsync(TestTime.Seconds(5));
        var options = initiated.TakeProviderInitiatedRun();
        Assert.IsNotNull(options);
        await fixture.Session.SendAsync(options).WithinAsync(TestTime.Seconds(5));

        var history = await fixture.Session.GetHistoryAsync();
        Assert.AreEqual(1, history.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.userMessage"));
        Assert.AreEqual(1, fixture.Server.Requests("turn/start").Length);
        Assert.AreEqual(0, fixture.Server.Requests("turn/steer").Length);
        Assert.IsTrue(history.OfType<AgentRawEvent>().Any(item => item.BackendEventType == "local.assistantMessage" && item.Raw.GetRawText().Contains("unsolicited answer", StringComparison.Ordinal)));
    }
}

internal sealed class CodexAcceptanceFixture : IAsyncDisposable
{
    internal string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "codealta-codex-phase3-" + Guid.NewGuid().ToString("N"));
    internal ScriptedCodexFactory Factory { get; } = new();
    internal FileSystemAgentSessionStore Store => new(new(Path));
    internal IAgentSession? Session { get; private set; }
    internal CodexModelProviderRuntime Provider { get; private set; } = null!;
    internal AgentRuntime Runtime { get; private set; } = null!;
    internal ScriptedCodexServer Server => Factory.Connections.Last();

    internal async Task CreateSessionAsync(IReadOnlyList<AgentToolDefinition>? tools = null, TimeSpan? controlTimeout = null)
    {
        Directory.CreateDirectory(Path);
        Provider = new(Factory.CreateOptions(controlTimeout: controlTimeout));
        Runtime = new(new("codex-server"), "Codex App Server", new()
        {
            StateRootPath = Path, Providers = [new() { Provider = Provider.RuntimeDescriptor, TurnExecutor = Provider.CreateTurnExecutor() }],
        });
        Session = await Runtime.CreateSessionAsync(new()
        {
            ProviderKey = "codex-server", Model = "test-model", WorkingDirectory = Path, Tools = tools ?? [],
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        });
    }
    internal Task<AgentRunId> WaitForNativeToolAsync()
    {
        var started = new TaskCompletionSource<AgentRunId>(TaskCreationOptions.RunContinuationsAsynchronously);
        Session!.Subscribe(item =>
        {
            if (item is AgentActivityEvent { Phase: AgentActivityPhase.Started, Name: "codex_native", RunId: { } run }) started.TrySetResult(run);
        });
        return started.Task.WithinAsync(TestTime.Seconds(5));
    }
    internal async Task CompletePendingTurnAsync()
    {
        await Server.ItemAsync("item/completed", "turn-1", ScriptedCodexServer.Command("pending", "completed", "observed output"));
        await Server.TextTurnAsync("turn-1", "final answer");
    }
    public async ValueTask DisposeAsync()
    {
        if (Session is not null) await Session.DisposeAsync();
        if (Runtime is not null) await Runtime.DisposeAsync();
        if (Provider is not null) await Provider.DisposeAsync();
        await Factory.DisposeAsync();
        if (Directory.Exists(Path)) Directory.Delete(Path, true);
    }
}
