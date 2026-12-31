using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Agent.Runtime;
using CodeAlta.CodexAppServer;

namespace CodeAlta.Agent.Codex.Tests;

[TestClass]
public sealed class CodexNativeChildRecoveryTests
{
    [TestMethod]
    public async Task WarmRootHistoryMismatch_RejectsReplacementAndKeepsTheChildUsable()
    {
        await using var fixture = new CodexNativeChildFixture();
        await fixture.StartAsync();
        await fixture.AttachAsync("child-a", "thread-1", "turn-1", "child-turn");
        await fixture.FinishRootAsync();
        await fixture.Core.Session.DisposeAsync();

        var root = fixture.Core.Context;
        var state = (await root.Store.GetStateAsync(root.Summary.SessionId))!;
        var history = await root.Store.ReadEventsAsync(root.Summary.SessionId);
        // Keep the original checkpoints but remove the conversation they attest to.
        var truncated = root with { State = state, History = [.. history.OfType<AgentRawEvent>().Where(item => item.BackendEventType == "codex.ownerCheckpoint")] };
        var refusal = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            fixture.Core.Executor.RecoverAsync(truncated, default).WithinAsync(TestTime.Seconds(5)));

        StringAssert.Contains(refusal.Message, "history replacement remains pending");
        Assert.IsTrue(fixture.Views["child-a"].CanControl);
        Assert.AreEqual(state.ProviderState!.Value.GetRawText(), (await root.Store.GetStateAsync(root.Summary.SessionId))!.ProviderState!.Value.GetRawText());
        var reply = await fixture.Server.ToolAsync("after-refusal", "identify", "child-turn", "call_tool", CodexBridgeTests.Call("identify"), "child-a");
        Assert.AreEqual("child:child-a", CodexBridgeTests.Output(reply));
        await fixture.FinishChildAsync("child-a", "child-turn", "child still running");
        fixture.AssertPassiveViews();
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task ColdChildResume_ResumesOriginalParentsBeforeChildrenAndPreservesReplacementRoot(bool replaceRoot, bool resolveNativeHome)
    {
        await using var fixture = new CodexNativeChildFixture();
        await fixture.StartAsync();
        await fixture.AttachAsync("child-a", "thread-1", "turn-1", "child-turn");
        await fixture.AttachAsync("grandchild", "child-a", "child-turn", "grandchild-turn");
        await fixture.FinishChildAsync("grandchild", "grandchild-turn", "original grandchild answer");
        await fixture.FinishChildAsync("child-a", "child-turn", "original child answer");
        await fixture.FinishRootAsync();
        var bindings = fixture.Views.Values.Select(view => view.Binding).ToArray();
        var requested = fixture.Views["grandchild"].Binding;
        var descriptions = fixture.Server.NativeThreads.Values.Select(item => item.DeepClone().AsObject()).ToArray();
        await fixture.Core.Session.DisposeAsync();
        await fixture.Core.Executor.DisposeAsync();
        fixture.Views.Clear();
        if (replaceRoot)
        {
            var summary = (await fixture.Core.Store.GetSessionSummaryAsync("session"))!;
            await fixture.Core.Store.UpsertSessionAsync(summary with { ProviderId = new("replacement"), ProviderKey = "replacement", ProtocolFamily = "replacement", ModelId = "replacement-model" });
            await fixture.Core.Store.UpsertStateAsync(new() { SessionId = "session", ProviderKey = "replacement", ProtocolFamily = "replacement", ProviderSessionId = "replacement-thread", UpdatedAt = DateTimeOffset.UtcNow });
        }
        var originalRootState = JsonSerializer.Serialize(await fixture.Core.Store.GetStateAsync("session"));
        var originalRootSummary = JsonSerializer.Serialize(await fixture.Core.Store.GetSessionSummaryAsync("session"));
        fixture.Core.Factory.Configure = server =>
        {
            foreach (var description in descriptions) server.NativeThreads[description["id"]!.GetValue<string>()] = description.DeepClone().AsObject();
            AddCompletedHistory(server, "child-a", "child-turn", "original child answer");
            AddCompletedHistory(server, "grandchild", "grandchild-turn", "original grandchild answer");
            server.OnRequest = async (fake, frame) =>
            {
                if (frame.GetProperty("method").GetString() == "thread/resume" && frame.GetProperty("params").GetProperty("threadId").GetString() is { } id && id != "thread-1")
                    await fake.StartNativeTurnAsync("fresh-" + id, id);
                return false;
            };
        };
        var home = resolveNativeHome ? CodexAppServerHome.Resolve(CodexAppServerHome.NativeDefault, fixture.Core.Path, "codex-server") : null;
        await using var executor = new CodexTurnExecutor(fixture.Core.Factory.CreateOptions(codexHome: home, controlTimeout: TestTime.Seconds(5)));
        await using var runtime = new AgentRuntime(new("codex-server"), "Codex App Server", new() { StateRootPath = fixture.Core.Path,
            Providers = [new() { Provider = fixture.Core.Context.Provider, TurnExecutor = executor }] });

        var resumed = (IAgentNativeSessionView)await runtime.ResumeSessionAsync(requested.SessionId, new() { NativeChildren = fixture.Host, OnPermissionRequest = DenyAsync }).WithinAsync(TestTime.Seconds(5));
        var parent = await fixture.WaitForViewAsync("child-a");
        var fresh = fixture.Server;
        var replies = await Task.WhenAll(fresh.ToolAsync("fresh-parent-call", "fresh-effect", "fresh-child-a", "call_tool", CodexBridgeTests.Call("identify"), "child-a"),
            fresh.ToolAsync("fresh-grandchild-call", "fresh-effect", "fresh-grandchild", "call_tool", CodexBridgeTests.Call("identify"), "grandchild"));
        await fixture.FinishChildAsync("grandchild", "fresh-grandchild", "recovered grandchild answer");
        await fixture.FinishChildAsync("child-a", "fresh-child-a", "recovered child answer");

        Assert.AreEqual(requested, resumed.Binding);
        Assert.AreEqual(bindings.Single(binding => binding.ThreadId == "child-a"), parent.Binding);
        CollectionAssert.AreEqual(new[] { "thread-1", "child-a", "grandchild" }, fresh.Requests("thread/resume").Select(frame => frame.GetProperty("params").GetProperty("threadId").GetString()).ToArray());
        CollectionAssert.AreEquivalent(new[] { "child:child-a", "child:grandchild" }, replies.Select(CodexBridgeTests.Output).ToArray());
        Assert.AreEqual(1, fixture.Executions["child-a"]);
        Assert.AreEqual(1, fixture.Executions["grandchild"]);
        Assert.AreEqual(0, fixture.RootExecutions);
        Assert.AreEqual(0, fresh.Requests("thread/start").Length);
        Assert.AreEqual(0, fresh.Requests("turn/start").Length);
        Assert.AreEqual(0, fresh.Requests("thread/inject_items").Length);
        Assert.AreEqual(2, fixture.Core.Factory.Connections.Count);
        Assert.AreEqual(originalRootState, JsonSerializer.Serialize(await fixture.Core.Store.GetStateAsync("session")));
        Assert.AreEqual(originalRootSummary, JsonSerializer.Serialize(await fixture.Core.Store.GetSessionSummaryAsync("session")));
        foreach (var view in fixture.Views.Values)
        {
            var history = await view.GetHistoryAsync();
            Assert.AreEqual(0, history.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.userMessage"));
            Assert.AreEqual(1, history.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.toolMessage"));
            Assert.AreEqual(1, history.OfType<AgentContentCompletedEvent>().Count(item => item.Kind == AgentContentKind.Assistant && item.Content.StartsWith("original ", StringComparison.Ordinal)));
            Assert.AreEqual(1, history.OfType<AgentContentCompletedEvent>().Count(item => item.Kind == AgentContentKind.Assistant && item.Content.StartsWith("recovered ", StringComparison.Ordinal)));
        }
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task OriginalChildJournal_OnlyResumesAnUnchangedObservedToolResult(bool edited, bool pinnedRoot)
    {
        await using var fixture = new CodexNativeChildFixture();
        await fixture.StartAsync();
        await fixture.AttachAsync("child-a", "thread-1", "turn-1", "child-turn");
        await fixture.FinishChildAsync("child-a", "child-turn", "original child answer");
        await fixture.FinishRootAsync();
        var binding = fixture.Views["child-a"].Binding;
        var description = fixture.Server.NativeThreads["child-a"].DeepClone().AsObject();
        await fixture.Core.Session.DisposeAsync();
        await fixture.Core.Executor.DisposeAsync();
        fixture.Views.Clear();

        var store = fixture.Core.Store;
        var home = CodexAppServerHome.Resolve(CodexAppServerHome.NativeDefault, fixture.Core.Path, "codex-server");
        if (pinnedRoot)
        {
            // The root has already migrated, but the child last ran with the original inherited home.
            home = Path.Combine(fixture.Core.Path, "pinned");
            var rootRaw = (await store.ReadEventsAsync(binding.RootSessionId)).OfType<AgentRawEvent>().Last(item => item.BackendEventType == "codex.ownerCheckpoint");
            var root = rootRaw.Raw.Deserialize(CodexRuntimeJsonContext.Default.CodexOwnerCheckpoint)!;
            root = root with { Sequence = root.Sequence + 1, CodexHome = Path.Combine(fixture.Core.Path, ".", "pinned") };
            await store.AppendEventsAsync(fixture.Core.Context.Provider.ProtocolFamily, binding.ProviderKey, binding.RootSessionId,
                [rootRaw with { Raw = JsonSerializer.SerializeToElement(root, CodexRuntimeJsonContext.Default.CodexOwnerCheckpoint) }]);
        }
        var history = await store.ReadEventsAsync(binding.SessionId);
        var state = (await store.GetStateAsync(binding.SessionId))!;
        var messages = AgentSession.ReplayConversation(history, state, normalizeMissingResults: false);
        const string url = "https://example.invalid/image?id=1";
        var image = new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Uri(url)]);
        var original = messages.Append(image).Select(message => message.ToJson()).Append(CodexLegacyRecoveryTests.CallJson).Append(CodexLegacyRecoveryTests.ResultJson);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", original))));
        var raw = history.OfType<AgentRawEvent>().Last(item => item.BackendEventType == "codex.childCheckpoint");
        var checkpoint = raw.Raw.Deserialize(CodexRuntimeJsonContext.Default.CodexOwnerCheckpoint)!;
        checkpoint = checkpoint with { Sequence = checkpoint.Sequence + 1, Binding = checkpoint.Binding with { HistoryMessages = messages.Count + 3, HistoryHash = hash } };
        var output = CodexLegacyRecoveryTests.ResultJson;
        if (edited) output = output.Replace("done", "edited", StringComparison.Ordinal);
        await store.AppendEventsAsync(state.ProtocolFamily!, binding.ProviderKey, binding.SessionId,
        [
            raw with { BackendEventType = "local.userMessage", Raw = AgentSession.SerializeAgentInput(new AgentInput([new AgentInputItem.ImageUrl(url)])) },
            raw with { BackendEventType = "local.assistantMessage", Raw = JsonElement.Parse(CodexLegacyRecoveryTests.CallJson) },
            raw with { BackendEventType = "local.toolMessage", Raw = JsonElement.Parse(output) },
            raw with { Raw = JsonSerializer.SerializeToElement(checkpoint, CodexRuntimeJsonContext.Default.CodexOwnerCheckpoint) },
        ]);
        fixture.Core.Factory.Configure = server =>
        {
            server.NativeThreads["child-a"] = description;
            AddCompletedHistory(server, "child-a", "child-turn", "original child answer");
        };
        await using var executor = new CodexTurnExecutor(fixture.Core.Factory.CreateOptions(codexHome: home));
        await using var runtime = new AgentRuntime(new("codex-server"), "Codex App Server", new() { StateRootPath = fixture.Core.Path,
            Providers = [new() { Provider = fixture.Core.Context.Provider, TurnExecutor = executor }] });

        var view = (IAgentNativeSessionView)await runtime.ResumeSessionAsync(binding.SessionId, new() { NativeChildren = fixture.Host, OnPermissionRequest = DenyAsync }).WithinAsync(TestTime.Seconds(5));
        Assert.AreEqual(!edited, view.CanControl);
        Assert.AreEqual(!edited, fixture.Views.ContainsKey("child-a"));
        Assert.AreEqual(!edited, fixture.Server.Requests("thread/resume").Any(frame => frame.GetProperty("params").GetProperty("threadId").GetString() == "child-a"));
        Assert.AreEqual(1, (await view.GetHistoryAsync()).OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.toolMessage"));
        Assert.AreEqual(0, fixture.Server.Requests("turn/start").Length);
        if (edited) Assert.AreEqual(state.ProviderState!.Value.GetRawText(), (await store.GetStateAsync(binding.SessionId))!.ProviderState!.Value.GetRawText());
    }

    [TestMethod]
    public async Task MissingOriginalProvider_OpensTheNativeJournalWithoutStartingAnAgent()
    {
        await using var fixture = new CodexNativeChildFixture();
        await fixture.StartAsync();
        await fixture.AttachAsync("child-a", "thread-1", "turn-1", "child-turn");
        await fixture.FinishChildAsync("child-a", "child-turn", "original child answer");
        await fixture.FinishRootAsync();
        var binding = fixture.Views["child-a"].Binding;
        await fixture.Core.Session.DisposeAsync();
        await fixture.Core.Executor.DisposeAsync();
        var ordinary = new IndependentCodexTestExecutor();
        var replacement = fixture.Core.Context.Provider with { ProviderKey = "replacement", ProtocolFamily = "replacement" };
        await using var runtime = new AgentRuntime(new("replacement"), "Replacement", new() { StateRootPath = fixture.Core.Path, Providers = [new() { Provider = replacement, TurnExecutor = ordinary }] });

        var view = (IAgentNativeSessionView)await runtime.ResumeSessionAsync(binding.SessionId, new() { OnPermissionRequest = DenyAsync });

        Assert.AreEqual(binding, view.Binding);
        Assert.IsFalse(view.CanControl);
        var history = await view.GetHistoryAsync();
        Assert.AreEqual(1, history.OfType<AgentContentCompletedEvent>().Count(item => item.Kind == AgentContentKind.Assistant && item.Content == "original child answer"));
        await Assert.ThrowsExactlyAsync<NotSupportedException>(() => view.SendAsync(new() { Input = AgentInput.Text("forbidden prompt") }));
        await Assert.ThrowsExactlyAsync<NotSupportedException>(() => runtime.ResumeSessionAsync(binding.SessionId, new() { ProviderKey = "replacement", OnPermissionRequest = DenyAsync }));
        Assert.AreEqual(0, ordinary.Requests.Count);
        Assert.AreEqual(1, fixture.Core.Factory.Connections.Count);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ActiveChildResume_AdoptsTheReturnedTurnAndUnfinishedNativeCommandWithoutAStartedNotification(bool stop)
    {
        await using var fixture = new CodexNativeChildFixture();
        await fixture.StartAsync();
        await fixture.AttachAsync("child-a", "thread-1", "turn-1", "child-turn");
        await fixture.FinishChildAsync("child-a", "child-turn", "original child answer");
        await fixture.FinishRootAsync();
        var binding = fixture.Views["child-a"].Binding;
        var description = fixture.Server.NativeThreads["child-a"].DeepClone().AsObject();
        await fixture.Core.Session.DisposeAsync();
        await fixture.Core.Executor.DisposeAsync();
        fixture.Views.Clear();
        fixture.Core.Factory.Configure = server =>
        {
            var unfinished = ScriptedCodexServer.Command("resumed-command", "inProgress");
            unfinished["cwd"] = binding.WorkingDirectory;
            var active = ScriptedCodexServer.Turn("resumed-turn", "inProgress", unfinished);
            var native = description.DeepClone().AsObject();
            native["status"] = new JsonObject { ["type"] = "active", ["activeFlags"] = new JsonArray() };
            native["turns"] = new JsonArray(active.DeepClone());
            server.NativeThreads["child-a"] = native;
            AddCompletedHistory(server, "child-a", "child-turn", "original child answer");
            server.ThreadTurns["child-a"].Add(active);
            var entry = ScriptedCodexServer.ItemEntry("resumed-turn", unfinished);
            entry["completedAtMs"] = null;
            server.ThreadItems["child-a"].Add(entry);
        };
        await using var executor = new CodexTurnExecutor(fixture.Core.Factory.CreateOptions(controlTimeout: TestTime.Seconds(5)));
        await using var runtime = new AgentRuntime(new("codex-server"), "Codex App Server", new() { StateRootPath = fixture.Core.Path,
            Providers = [new() { Provider = fixture.Core.Context.Provider, TurnExecutor = executor }] });

        var execution = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new AgentNativeChildHost
        {
            PrepareAsync = fixture.Host.PrepareAsync,
            AttachedAsync = fixture.Host.AttachedAsync,
            PrepareTurnAsync = (child, _, token) =>
            {
                execution.TrySetResult(token);
                return fixture.Host.PrepareAsync(child, token);
            },
        };
        var view = (IAgentNativeSessionView)await runtime.ResumeSessionAsync(binding.SessionId, new() { NativeChildren = host, OnPermissionRequest = DenyAsync }).WithinAsync(TestTime.Seconds(5));
        var callId = "codex:child-a:resumed-turn:resumed-command";
        var history = await fixture.WaitForHistoryAsync(view, items => items.OfType<AgentActivityEvent>().Any(item => item.Kind == AgentActivityKind.ToolCall && item.Phase == AgentActivityPhase.Started && item.ActivityId == callId));
        var run = history.OfType<AgentActivityEvent>().Single(item => item.Kind == AgentActivityKind.Turn && item.Phase == AgentActivityPhase.Started && item.RunId?.Value == "codex:child-a:resumed-turn").RunId!.Value;
        // A slow synchronous subscriber can still be consuming the last delta when the
        // interrupted turn cancels host work. Force that ordering without delaying the reader.
        var hostToken = await execution.Task.WithinAsync(TestTime.Seconds(5));
        var canceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (stop)
        {
            // Ensure the command worker has yielded and the turn reader is running independently.
            await fixture.Server.NotifyAsync("turn/diff/updated", new JsonObject { ["threadId"] = "child-a", ["turnId"] = "resumed-turn", ["diff"] = "resumed diff" });
            await fixture.WaitForHistoryAsync(view, items => items.OfType<AgentSessionUpdateEvent>().Any(item => item.RunId == run && item.Kind == AgentSessionUpdateKind.DiffUpdated));
        }
        using var listener = view.Subscribe(item =>
        {
            if (stop && item is AgentContentDeltaEvent { Delta: "owned resumed output" })
                canceled.TrySetResult(hostToken.WaitHandle.WaitOne(TestTime.Seconds(5)));
        });
        await fixture.Server.NotifyAsync("item/commandExecution/outputDelta", new JsonObject { ["threadId"] = "child-a", ["turnId"] = "resumed-turn", ["itemId"] = "resumed-command", ["delta"] = "owned resumed output" });
        await fixture.WaitForHistoryAsync(view, items => items.OfType<AgentContentDeltaEvent>().Any(item => item.Kind == AgentContentKind.CommandOutput && item.Delta == "owned resumed output"));
        if (stop)
        {
            var targeted = (IAgentTargetedAbortProvider)view;
            Assert.AreEqual(AgentTargetedAbortOutcome.TargetNotActive, await targeted.AbortRunAsync(new("codex:child-a:other-turn")));
            Assert.AreEqual(AgentTargetedAbortOutcome.CancellationSignalled, await targeted.AbortRunAsync(run));
            var interruption = fixture.Server.Requests("turn/interrupt").Single().GetProperty("params");
            Assert.AreEqual("child-a", interruption.GetProperty("threadId").GetString());
            Assert.AreEqual("resumed-turn", interruption.GetProperty("turnId").GetString());
        }
        var completed = ScriptedCodexServer.Command("resumed-command", stop ? "failed" : "completed", "owned resumed final output");
        completed["exitCode"] = stop ? 130 : 0;
        await fixture.Server.ItemAsync("item/completed", "resumed-turn", completed, "child-a");
        if (stop) await fixture.Server.CompleteAsync("resumed-turn", "interrupted", threadId: "child-a");
        else await fixture.Server.TextTurnAsync("resumed-turn", "resumed child final answer", "child-a");
        if (stop) Assert.IsTrue(await canceled.Task.WithinAsync(TestTime.Seconds(5)));
        history = await fixture.WaitForHistoryAsync(view, items => items.OfType<AgentActivityEvent>().Any(item => item.Kind == AgentActivityKind.Turn && item.RunId == run && item.Phase is AgentActivityPhase.Completed or AgentActivityPhase.Canceled));

        var result = history.OfType<AgentRawEvent>().Where(item => item.BackendEventType == "local.toolMessage")
            .SelectMany(item => item.Raw.Deserialize(AgentJsonSerializerContext.Default.AgentConversationMessage)!.Parts.OfType<AgentMessagePart.ToolResult>()).Single(item => item.CallId == callId).Result;
        Assert.AreEqual(AgentToolResultOrigin.Observed, result.Origin);
        Assert.AreEqual(!stop, result.Success);
        StringAssert.Contains(string.Join("\n", result.Items.OfType<AgentToolResultItem.Text>().Select(item => item.Value)), "owned resumed final output");
        Assert.AreEqual(1, history.OfType<AgentContentDeltaEvent>().Count(item => item.Delta == "owned resumed output" && item.ContentId.StartsWith(callId, StringComparison.Ordinal)));
        Assert.AreEqual(stop ? 0 : 1, history.OfType<AgentContentCompletedEvent>().Count(item => item.Kind == AgentContentKind.Assistant && item.Content == "resumed child final answer"));
        Assert.AreEqual(0, fixture.Executions.Count);
        Assert.AreEqual(0, fixture.RootExecutions);
        Assert.AreEqual(0, fixture.Server.Requests("thread/start").Length);
        Assert.AreEqual(0, fixture.Server.Requests("turn/start").Length);
        Assert.AreEqual(0, fixture.Server.Requests("thread/inject_items").Length);
        Assert.AreEqual(2, fixture.Core.Factory.Connections.Count);
    }

    private static void AddCompletedHistory(ScriptedCodexServer server, string thread, string turn, string text)
    {
        var item = new JsonObject { ["type"] = "agentMessage", ["id"] = "answer-" + turn, ["text"] = text, ["phase"] = "final_answer" };
        server.ThreadTurns[thread] = [ScriptedCodexServer.Turn(turn, "completed", item)];
        server.ThreadItems[thread] = [ScriptedCodexServer.ItemEntry(turn, item)];
    }
    private static Task<AgentPermissionDecision> DenyAsync(AgentPermissionRequest request, CancellationToken token) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.Deny));
}

internal sealed class IndependentCodexTestExecutor : IModelProviderTurnExecutor
{
    internal List<AgentTurnRequest> Requests { get; } = [];
    public Task<AgentTurnResponse> ExecuteTurnAsync(AgentTurnRequest request, Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Requests.Add(request);
        return Task.FromResult(new AgentTurnResponse { AssistantMessage = new(AgentConversationRole.Assistant, [new AgentMessagePart.Text("ordinary editable session answer")]) });
    }
}
