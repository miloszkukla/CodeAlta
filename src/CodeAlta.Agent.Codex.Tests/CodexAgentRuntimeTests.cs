using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Agent.Runtime;

namespace CodeAlta.Agent.Codex.Tests;

[TestClass]
public sealed class CodexAgentRuntimeTests
{
    [TestMethod]
    public async Task CoreSession_PersistsNativeBindingAndPendingInputBeforeTurnStart()
    {
        using var directory = new TestDirectory();
        var store = new FileSystemAgentSessionStore(new(directory.Path));
        JsonElement? atTurnStart = null;
        string? sessionId = null;
        await using var factory = new ScriptedCodexFactory
        {
            Configure = server => server.OnRequest = async (_, frame) =>
            {
                if (frame.GetProperty("method").GetString() == "turn/start")
                {
                    var persisted = await store.GetStateAsync(sessionId!);
                    Assert.IsNotNull(persisted);
                    atTurnStart = persisted.ProviderState?.Clone();
                    Assert.AreEqual("thread-1", persisted.ProviderSessionId);
                }
                return false;
            },
        };
        await using var provider = new CodexModelProviderRuntime(factory.CreateOptions());
        await using var runtime = CreateRuntime(directory.Path, provider);
        await using var session = await runtime.CreateSessionAsync(CreateSessionOptions(directory.Path));
        sessionId = session.SessionId;

        var runId = await session.SendAsync(new() { Input = AgentInput.Text("one") }).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.IsNotNull(atTurnStart);
        Assert.IsTrue(atTurnStart.Value.GetProperty("InputPending").GetBoolean());
        Assert.AreEqual(runId.Value, atTurnStart.Value.GetProperty("InputAttemptId").GetString());
        Assert.IsFalse(atTurnStart.Value.GetProperty("BootstrapAcknowledged").GetBoolean());
        var final = await store.GetStateAsync(session.SessionId);
        Assert.IsNotNull(final?.ProviderState);
        Assert.IsFalse(final.ProviderState.Value.GetProperty("InputPending").GetBoolean());
        Assert.IsTrue(final.ProviderState.Value.GetProperty("BootstrapAcknowledged").GetBoolean());
        Assert.AreEqual(1, factory.Connections[0].Requests("turn/start").Length);
        var history = await session.GetHistoryAsync();
        Assert.AreEqual(0, history.OfType<AgentErrorEvent>().Count());
        Assert.AreEqual(1, history.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.assistantMessage"));
    }

    [TestMethod]
    public async Task CoreSessionResume_PreservesUnobservedToolCallsBeforeCodexReconciliation()
    {
        using var directory = new TestDirectory();
        var store = new FileSystemAgentSessionStore(new(directory.Path));
        await using var factory = new ScriptedCodexFactory();
        await using var provider = new CodexModelProviderRuntime(factory.CreateOptions());
        await using var runtime = CreateRuntime(directory.Path, provider);
        string sessionId;
        await using (var initial = await runtime.CreateSessionAsync(CreateSessionOptions(directory.Path))) sessionId = initial.SessionId;
        var assistant = new AgentConversationMessage(AgentConversationRole.Assistant,
            [new AgentMessagePart.ToolCall("unobserved-call", "historical_native", JsonDocument.Parse("{}").RootElement.Clone())]);
        await store.AppendEventsAsync("codex-app-server", "codex-server", sessionId,
        [
            new AgentRawEvent(new("codex-server"), sessionId, DateTimeOffset.UtcNow, "local.userMessage", JsonSerializer.SerializeToElement(AgentInput.Text("old prompt"), AgentJsonSerializerContext.Default.AgentInput)),
            new AgentRawEvent(new("codex-server"), sessionId, DateTimeOffset.UtcNow, "local.assistantMessage", JsonSerializer.SerializeToElement(assistant, AgentJsonSerializerContext.Default.AgentConversationMessage)),
        ]);
        await using var resumed = await runtime.ResumeSessionAsync(sessionId, new() { WorkingDirectory = directory.Path, OnPermissionRequest = AllowAsync });

        await resumed.SendAsync(new() { Input = AgentInput.Text("continue") }).WaitAsync(TimeSpan.FromSeconds(5));

        var input = factory.Connections.Single().Requests("turn/start").Single().GetProperty("params").GetProperty("input");
        var preamble = input[0].GetProperty("text").GetString()!;
        StringAssert.Contains(preamble, "unobserved-call");
        StringAssert.Contains(preamble, "historical_native");
        Assert.IsFalse(preamble.Contains("aborted", StringComparison.Ordinal));
        Assert.IsFalse(preamble.Contains("toolResult", StringComparison.Ordinal));
        Assert.AreEqual("continue", input[1].GetProperty("text").GetString());
        Assert.AreEqual(0, (await resumed.GetHistoryAsync()).OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.toolMessage"));
    }

    [TestMethod]
    public async Task CoreSession_CancellationDuringNativeToolWait_JoinsInterruptionBeforeAnotherSend()
    {
        using var directory = new TestDirectory();
        await using var factory = new ScriptedCodexFactory
        {
            Configure = server => server.OnTurn = (fake, _, turnId) => fake.ItemAsync("item/started", turnId, ScriptedCodexServer.Command("pending", "inProgress")),
        };
        await using var provider = new CodexModelProviderRuntime(factory.CreateOptions());
        await using var runtime = CreateRuntime(directory.Path, provider);
        await using var session = await runtime.CreateSessionAsync(CreateSessionOptions(directory.Path));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = session.Subscribe(item =>
        {
            if (item is AgentActivityEvent { Phase: AgentActivityPhase.Started, Name: "codex_native" }) started.TrySetResult();
        });
        using var cancellation = new CancellationTokenSource();
        var pending = session.SendAsync(new() { Input = AgentInput.Text("first") }, cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.IsTrue(factory.Connections[0].Interrupted.Task.IsCompletedSuccessfully);
        var interruption = factory.Connections[0].Requests("turn/interrupt").Single().GetProperty("params");
        Assert.AreEqual("thread-1", interruption.GetProperty("threadId").GetString());
        Assert.AreEqual("turn-1", interruption.GetProperty("turnId").GetString());
        await Assert.ThrowsAsync<IOException>(() => factory.Connections[0].Client.AccountReadAsync(new()));
        factory.Configure = null;
        var uncertain = await Assert.ThrowsAsync<InvalidOperationException>(() => session.SendAsync(new() { Input = AgentInput.Text("second") }).WaitAsync(TimeSpan.FromSeconds(5)));
        StringAssert.Contains(uncertain.Message, "uncertain");
        Assert.AreEqual(1, factory.Connections.Sum(server => server.Requests("turn/start").Length));
    }

    [TestMethod]
    public async Task CoreSession_ImagePruningPreservesCanonicalNativeBinding()
    {
        using var directory = new TestDirectory();
        await using var factory = new ScriptedCodexFactory();
        await using var provider = new CodexModelProviderRuntime(factory.CreateOptions());
        await using var runtime = CreateRuntime(directory.Path, provider);
        await using var session = await runtime.CreateSessionAsync(CreateSessionOptions(directory.Path));

        await session.SendAsync(new() { Input = new([new AgentInputItem.Text("image"), new AgentInputItem.ImageUrl("data:image/png;base64,AQID")]) });
        await session.SendAsync(new() { Input = AgentInput.Text("next") });

        Assert.AreEqual(1, factory.Connections.Count);
        Assert.AreEqual(1, factory.Connections[0].Requests("thread/start").Length);
        var turns = factory.Connections[0].Requests("turn/start");
        Assert.AreEqual(2, turns.Length);
        var input = turns[1].GetProperty("params").GetProperty("input");
        Assert.AreEqual(1, input.GetArrayLength());
        Assert.AreEqual("next", input[0].GetProperty("text").GetString());
    }

    [TestMethod]
    public async Task CoreSession_NativeCompactionPreservesTheReducedAuthoritativeWindow()
    {
        using var directory = new TestDirectory();
        var store = new FileSystemAgentSessionStore(new(directory.Path));
        var turns = 0;
        await using var factory = new ScriptedCodexFactory
        {
            Configure = server => server.OnTurn = async (fake, _, turnId) =>
            {
                var count = ++turns == 1 ? 100_000L : 20_000L;
                var tokens = new JsonObject { ["inputTokens"] = count, ["outputTokens"] = 0L, ["cachedInputTokens"] = 0L, ["reasoningOutputTokens"] = 0L, ["totalTokens"] = count };
                await fake.NotifyAsync("thread/tokenUsage/updated", new JsonObject
                {
                    ["threadId"] = fake.ThreadId, ["turnId"] = turnId,
                    ["tokenUsage"] = new JsonObject { ["last"] = tokens.DeepClone(), ["total"] = tokens, ["modelContextWindow"] = 200_000L },
                });
                await fake.TextTurnAsync(turnId, "answer");
            },
        };
        await using var provider = new CodexModelProviderRuntime(factory.CreateOptions());
        await using var runtime = CreateRuntime(directory.Path, provider);
        await using var session = await runtime.CreateSessionAsync(CreateSessionOptions(directory.Path));

        await session.SendAsync(new() { Input = AgentInput.Text("first") });
        Assert.AreEqual(100_000L, (await store.GetStateAsync(session.SessionId))!.Usage!.CurrentTokens);
        await session.SendAsync(new() { Input = AgentInput.Text("after native compaction") });

        var usage = (await store.GetStateAsync(session.SessionId))!.Usage!;
        Assert.AreEqual(20_000L, usage.CurrentTokens);
        Assert.AreEqual(200_000L, usage.TokenLimit);
        Assert.AreEqual("Active context window", usage.Window!.Label);
        Assert.AreEqual(AgentUsageSource.CodexSessionTokenUsageUpdated, usage.Source);
        Assert.AreEqual(1, factory.Connections.Count);
    }

    private static AgentRuntime CreateRuntime(string root, CodexModelProviderRuntime provider) => new(new("codex-server"), "Codex App Server", new()
    {
        StateRootPath = root,
        Providers = [new() { Provider = provider.RuntimeDescriptor, TurnExecutor = provider.CreateTurnExecutor() }],
    });
    private static AgentSessionCreateOptions CreateSessionOptions(string root) => new()
    {
        ProviderKey = "codex-server", Model = "test-model", WorkingDirectory = root, OnPermissionRequest = AllowAsync,
    };
    private static Task<AgentPermissionDecision> AllowAsync(AgentPermissionRequest request, CancellationToken token)
        => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce));

    private sealed class TestDirectory : IDisposable
    {
        internal string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "codealta-codex-tests-" + Guid.NewGuid().ToString("N"));
        internal TestDirectory() => Directory.CreateDirectory(Path);
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
