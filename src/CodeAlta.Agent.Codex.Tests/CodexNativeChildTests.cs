using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Agent.Runtime;
using SkiaSharp;

namespace CodeAlta.Agent.Codex.Tests;

[TestClass]
public sealed class CodexNativeChildTests
{
    [TestMethod]
    public async Task NativeChild_MasksQuestionsAndToolOutputAndRetainsSecretAnswersAgainstEchoes()
    {
        AgentUserInputRequest? shown = null;
        await using var fixture = new CodexNativeChildFixture
        {
            SecretMasker = new(() => ["machine-secret"]),
            Input = (prompt, _) =>
            {
                shown = prompt;
                return Task.FromResult(new AgentUserInputResponse(new Dictionary<string, string> { ["value"] = "private-answer" }));
            },
            ToolFactory = _ => [CodexBridgeTests.Tool("echo", (_, _) => Task.FromResult(CodexBridgeTests.Result("machine-secret private-answer")))],
        };
        await fixture.StartAsync();
        await fixture.AttachAsync("child-a", "thread-1", "turn-1", "child-turn");
        var view = await fixture.WaitForViewAsync("child-a");
        var answer = await fixture.Server.RequestHostAsync("question", "item/tool/requestUserInput", new()
        {
            ["threadId"] = "child-a", ["turnId"] = "child-turn", ["itemId"] = "prompt", ["isBlocking"] = true,
            ["questions"] = JsonNode.Parse("""[{"id":"value","header":"Value","question":"Replace machine-secret?","isSecret":true}]"""),
        });
        var result = await fixture.Server.ToolAsync("tool", "echo", "child-turn", "call_tool", CodexBridgeTests.Call("echo"), "child-a");
        await fixture.Server.TextTurnAsync("child-turn", "received private-answer", "child-a");
        var history = await fixture.WaitForHistoryAsync(view, events => events.OfType<AgentSessionUpdateEvent>().Any(item => item.Kind == AgentSessionUpdateKind.Idle));
        await fixture.FinishRootAsync();

        Assert.AreEqual("Replace ***?", shown!.Form.Prompts.Single().Question);
        Assert.AreEqual("private-answer", answer.GetProperty("result").GetProperty("answers").GetProperty("value").GetProperty("answers")[0].GetString());
        Assert.AreEqual("*** ***", CodexBridgeTests.Output(result));
        Assert.AreEqual("received ***", history.OfType<AgentContentCompletedEvent>().Single(item => item.Kind == AgentContentKind.Assistant).Content);
        var journal = string.Join("\n", history.Select(item => item.ToJson()));
        Assert.IsFalse(journal.Contains("machine-secret", StringComparison.Ordinal));
        Assert.IsFalse(journal.Contains("private-answer", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task EarlyChildTraffic_WaitsForSpawningProofAndDurableHostAttachment()
    {
        await using var fixture = new CodexNativeChildFixture();
        var preparing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePrepare = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attaching = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAttach = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.BeforePrepare = async (_, _) => { preparing.TrySetResult(); await releasePrepare.Task; };
        fixture.BeforeAttached = async (_, _, _) => { attaching.TrySetResult(); await releaseAttach.Task; };
        await fixture.StartAsync();
        await fixture.AnnounceAsync("child-a", "thread-1", "child-turn");
        var response = fixture.Server.ToolAsync("early-call", "identify", "child-turn", "call_tool", CodexBridgeTests.Call("identify"), "child-a");

        try
        {
            var unproven = await fixture.WaitForBindingAsync("child-a");
            Assert.IsTrue(!unproven.TryGetProperty("ParentTurnId", out var parentTurn) || parentTurn.ValueKind == JsonValueKind.Null);
            Assert.IsFalse(preparing.Task.IsCompleted);
            Assert.IsFalse(response.IsCompleted);
            Assert.AreEqual(0, fixture.Executions.Count);
            await fixture.Server.ProveChildAsync("thread-1", "turn-1", "child-a");
            await preparing.Task.WithinAsync(TestTime.Seconds(5));
            Assert.IsFalse(response.IsCompleted);
            Assert.AreEqual(0, fixture.Executions.Count);
            releasePrepare.TrySetResult();
            await attaching.Task.WithinAsync(TestTime.Seconds(5));
            Assert.IsFalse(response.IsCompleted);
            Assert.AreEqual(0, fixture.Executions.Count);
            var committed = await fixture.Core.Store.GetSessionSummaryAsync(unproven.GetProperty("SessionId").GetString()!);
            Assert.AreEqual("turn-1", committed!.NativeBinding!.ParentTurnId);
        }
        finally { releasePrepare.TrySetResult(); releaseAttach.TrySetResult(); }
        var view = await fixture.WaitForViewAsync("child-a");
        Assert.AreEqual("child:child-a", CodexBridgeTests.Output(await response));
        var duplicate = await fixture.Server.ToolAsync("duplicate-call", "identify", "child-turn", "call_tool", CodexBridgeTests.Call("identify"), "child-a");
        Assert.AreEqual("child:child-a", CodexBridgeTests.Output(duplicate));
        await fixture.FinishChildAsync("child-a", "child-turn", "child final answer");
        await fixture.FinishRootAsync();

        Assert.AreEqual(1, fixture.Executions["child-a"]);
        Assert.AreEqual(0, fixture.RootExecutions);
        Assert.AreEqual(fixture.Core.Session.SessionId, view.Binding.RootSessionId);
        Assert.AreEqual("thread-1", view.Binding.RootThreadId);
        Assert.AreEqual("thread-1", view.Binding.ParentThreadId);
        Assert.AreEqual("turn-1", view.Binding.ParentTurnId);
        Assert.AreEqual("session", view.Binding.NativeSessionId);
        Assert.AreEqual(fixture.ChildPath("child-a"), view.WorkspacePath);
        var history = await view.GetHistoryAsync();
        Assert.IsTrue(history.All(item => item.SessionId == view.SessionId));
        Assert.AreEqual(1, history.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.toolMessage" && item.Raw.GetRawText().Contains("codex:child-a:child-turn:identify", StringComparison.Ordinal)));
        Assert.AreEqual(0, history.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.userMessage"));
        fixture.AssertPassiveViews();
    }

    [TestMethod]
    public async Task ChildToolsApprovalsAndImages_UseTheChildContextAndJournal()
    {
        await using var fixture = new CodexNativeChildFixture();
        await fixture.StartAsync();
        await fixture.AttachAsync("child-a", "thread-1", "turn-1", "child-turn");
        var view = await fixture.WaitForViewAsync("child-a");

        var approval = await fixture.Server.RequestHostAsync("child-approval", "item/commandExecution/requestApproval", new JsonObject
        {
            ["threadId"] = "child-a", ["turnId"] = "child-turn", ["itemId"] = "permission", ["startedAtMs"] = 100L, ["command"] = "child command", ["cwd"] = fixture.ChildPath("child-a"),
        });
        var images = await fixture.Server.ToolAsync("child-images", "images", "child-turn", "call_tool", CodexBridgeTests.Call("images"), "child-a");
        await fixture.FinishChildAsync("child-a", "child-turn", "child done");
        await fixture.FinishRootAsync();

        Assert.AreEqual("accept", approval.GetProperty("result").GetProperty("decision").GetString());
        var permission = fixture.Permissions.Single();
        Assert.AreEqual(view.SessionId, permission.SessionId);
        Assert.AreEqual(fixture.ChildPath("child-a"), ((AgentCommandPermissionRequest)permission).WorkingDirectory);
        Assert.AreEqual(0, fixture.RootPermissions);
        Assert.AreEqual(0, fixture.RootExecutions);
        Assert.AreEqual(1, fixture.Executions["child-a"]);
        var content = images.GetProperty("result").GetProperty("contentItems").EnumerateArray().Where(item => item.GetProperty("type").GetString() == "inputImage").ToArray();
        Assert.AreEqual(2, content.Length);
        foreach (var item in content)
        {
            var url = item.GetProperty("imageUrl").GetString()!;
            StringAssert.StartsWith(url, "data:image/png;base64,");
            using var decoded = SKBitmap.Decode(Convert.FromBase64String(url["data:image/png;base64,".Length..]));
            Assert.AreEqual(1, decoded.Width);
            Assert.AreEqual(1, decoded.Height);
        }
        var history = await view.GetHistoryAsync();
        Assert.AreEqual(1, history.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.toolMessage" && item.Raw.GetRawText().Contains("codex:child-a:child-turn:images", StringComparison.Ordinal)));
        Assert.IsTrue(history.OfType<AgentSessionUpdateEvent>().Any());
        fixture.AssertPassiveViews();
    }

    [TestMethod]
    public async Task PassiveChildView_InterruptsTheTurnFromItsFirstStartedEvent()
    {
        await using var fixture = new CodexNativeChildFixture();
        var stopped = new TaskCompletionSource<Task<AgentTargetedAbortOutcome>>(TaskCreationOptions.RunContinuationsAsynchronously);
        IDisposable? subscription = null;
        fixture.BeforeAttached = (view, _, _) =>
        {
            subscription = view.Subscribe(item =>
            {
                if (item is AgentActivityEvent { Kind: AgentActivityKind.Turn, Phase: AgentActivityPhase.Started, RunId: { } run })
                    stopped.TrySetResult(((IAgentTargetedAbortProvider)view).AbortRunAsync(run));
            });
            return Task.CompletedTask;
        };
        await fixture.StartAsync();
        await fixture.AttachAsync("child-a", "thread-1", "turn-1", "child-turn");
        using (subscription)
        {
            var outcome = await stopped.Task.Unwrap().WithinAsync(TestTime.Seconds(5));
            await fixture.Server.CompleteAsync("child-turn", "interrupted", threadId: "child-a");
            await fixture.FinishRootAsync();
            Assert.AreEqual(AgentTargetedAbortOutcome.CancellationSignalled, outcome);
            var interruption = fixture.Server.Requests("turn/interrupt").Single().GetProperty("params");
            Assert.AreEqual("child-a", interruption.GetProperty("threadId").GetString());
            Assert.AreEqual("child-turn", interruption.GetProperty("turnId").GetString());
        }
    }

    [TestMethod]
    public async Task PassiveChildView_RejectsDirectAgentControlsAndStopsOnlyItsExactRun()
    {
        await using var fixture = new CodexNativeChildFixture();
        await fixture.StartAsync();
        await fixture.AttachAsync("child-a", "thread-1", "turn-1", "child-turn");
        var view = await fixture.WaitForViewAsync("child-a");
        var history = await fixture.WaitForHistoryAsync(view, items => items.OfType<AgentActivityEvent>().Any(item => item.Kind == AgentActivityKind.Turn && item.Phase == AgentActivityPhase.Started && item.RunId is not null));
        var run = history.OfType<AgentActivityEvent>().First(item => item.Kind == AgentActivityKind.Turn && item.Phase == AgentActivityPhase.Started).RunId!.Value;

        await Assert.ThrowsExactlyAsync<NotSupportedException>(() => view.SendAsync(new() { Input = AgentInput.Text("forbidden prompt") }));
        await Assert.ThrowsExactlyAsync<NotSupportedException>(() => view.SteerAsync(new() { Input = AgentInput.Text("forbidden steer"), ExpectedRunId = run }));
        await Assert.ThrowsExactlyAsync<NotSupportedException>(() => view.CompactAsync());
        Assert.IsTrue(view.CanControl);
        var targeted = (IAgentTargetedAbortProvider)view;
        Assert.AreEqual(AgentTargetedAbortOutcome.TargetNotActive, await targeted.AbortRunAsync(new("foreign-run")));
        Assert.AreEqual(0, fixture.Server.Requests("turn/interrupt").Length);
        var stopped = targeted.AbortRunAsync(run);
        await fixture.Server.Interrupted.Task.WithinAsync(TestTime.Seconds(5));
        var interruption = fixture.Server.Requests("turn/interrupt").Single().GetProperty("params");
        Assert.AreEqual("child-a", interruption.GetProperty("threadId").GetString());
        Assert.AreEqual("child-turn", interruption.GetProperty("turnId").GetString());
        await fixture.Server.CompleteAsync("child-turn", "interrupted", threadId: "child-a");
        Assert.AreEqual(AgentTargetedAbortOutcome.CancellationSignalled, await stopped);
        await fixture.FinishRootAsync();
        Assert.AreEqual(0, fixture.Executions.Count);
        fixture.AssertPassiveViews();
    }

    [TestMethod]
    public async Task ConcurrentAndNestedChildren_KeepTheirImmediateParentAndToolIdentities()
    {
        await using var fixture = new CodexNativeChildFixture();
        await fixture.StartAsync();
        await Task.WhenAll(fixture.AttachAsync("child-a", "thread-1", "turn-1", "child-turn-a"), fixture.AttachAsync("child-b", "thread-1", "turn-1", "child-turn-b"));
        await fixture.AttachAsync("grandchild", "child-a", "child-turn-a", "grandchild-turn");
        var replies = await Task.WhenAll(fixture.Server.ToolAsync("a-call", "same-call", "child-turn-a", "call_tool", CodexBridgeTests.Call("identify"), "child-a"),
            fixture.Server.ToolAsync("b-call", "same-call", "child-turn-b", "call_tool", CodexBridgeTests.Call("identify"), "child-b"),
            fixture.Server.ToolAsync("grandchild-call", "same-call", "grandchild-turn", "call_tool", CodexBridgeTests.Call("identify"), "grandchild"));
        await fixture.FinishChildAsync("grandchild", "grandchild-turn", "grandchild answer");
        await fixture.FinishChildAsync("child-a", "child-turn-a", "child a answer");
        await fixture.FinishChildAsync("child-b", "child-turn-b", "child b answer");
        await fixture.FinishRootAsync();

        CollectionAssert.AreEquivalent(new[] { "child:child-a", "child:child-b", "child:grandchild" }, replies.Select(CodexBridgeTests.Output).ToArray());
        Assert.AreEqual(3, fixture.Views.Count);
        Assert.AreEqual(0, fixture.RootExecutions);
        Assert.IsTrue(fixture.Executions.Values.All(count => count == 1));
        var grandchild = fixture.Views["grandchild"].Binding;
        Assert.AreEqual(fixture.Views["child-a"].SessionId, grandchild.ParentSessionId);
        Assert.AreEqual("child-a", grandchild.ParentThreadId);
        Assert.AreEqual("child-turn-a", grandchild.ParentTurnId);
        Assert.AreEqual(fixture.Core.Session.SessionId, grandchild.RootSessionId);
        foreach (var view in fixture.Views.Values)
        {
            var history = await view.GetHistoryAsync();
            var result = history.OfType<AgentRawEvent>().Single(item => item.BackendEventType == "local.toolMessage");
            StringAssert.Contains(result.Raw.GetRawText(), "codex:" + view.Binding.ThreadId + ":");
            Assert.AreEqual(0, history.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.userMessage"));
        }
        fixture.AssertPassiveViews();
    }

    [TestMethod]
    [DataRow("foreign-session")]
    [DataRow("foreign-root")]
    [DataRow("cycle")]
    [DataRow("direct-input")]
    [DataRow("wrong-spawning-parent")]
    public async Task UnverifiedChildAncestry_DeniesEffectsWithoutBorrowingTheRootContext(string mismatch)
    {
        await using var fixture = new CodexNativeChildFixture();
        await fixture.StartAsync();
        var child = fixture.Server.DescribeChild("unrelated", "thread-1", fixture.ChildPath("unrelated"));
        switch (mismatch)
        {
            case "foreign-session": child["sessionId"] = "foreign-session"; break;
            case "foreign-root": child["parentThreadId"] = "foreign-root"; break;
            case "cycle": child["parentThreadId"] = "unrelated"; break;
            case "direct-input": child["canAcceptDirectInput"] = true; break;
        }
        await fixture.Server.StartChildThreadAsync("unrelated");
        await fixture.Server.StartNativeTurnAsync("unrelated-turn", "unrelated");
        var reply = fixture.Server.ToolAsync("foreign-call", "effect", "unrelated-turn", "call_tool", CodexBridgeTests.Call("identify"), "unrelated");
        if (mismatch == "wrong-spawning-parent") await fixture.Server.ProveChildAsync("wrong-parent", "wrong-turn", "unrelated");
        Assert.IsFalse((await reply).GetProperty("result").GetProperty("success").GetBoolean());
        await fixture.FinishRootAsync();

        Assert.AreEqual(0, fixture.Views.Count);
        Assert.AreEqual(0, fixture.Prepared.Count);
        Assert.AreEqual(0, fixture.Executions.Count);
        Assert.AreEqual(0, fixture.RootExecutions);
        await fixture.Server.Client.AccountReadAsync(new());
        var history = await fixture.Core.Store.ReadEventsAsync(fixture.Core.Session.SessionId);
        Assert.IsTrue(history.OfType<AgentRawEvent>().Any(item => item.BackendEventType == "codex.childUnavailable" && item.Raw.GetRawText().Contains("unrelated", StringComparison.Ordinal)));
        Assert.AreEqual(0, fixture.Server.Requests("thread/resume").Count(frame => frame.GetProperty("params").GetProperty("threadId").GetString() == "unrelated"));
        fixture.AssertPassiveViews();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FailedChildHostAttachment_DeniesQueuedEffectsAndKeepsTheRootDraining(bool failAttached)
    {
        await using var fixture = new CodexNativeChildFixture();
        if (failAttached) fixture.BeforeAttached = (_, _, _) => throw new IOException("child attachment failed");
        else fixture.BeforePrepare = (_, _) => throw new IOException("child context failed");
        await fixture.StartAsync();
        await fixture.AnnounceAsync("child-a", "thread-1", "child-turn");
        var reply = fixture.Server.ToolAsync("unattached-call", "effect", "child-turn", "call_tool", CodexBridgeTests.Call("identify"), "child-a");
        await fixture.Server.ProveChildAsync("thread-1", "turn-1", "child-a");
        Assert.IsFalse((await reply).GetProperty("result").GetProperty("success").GetBoolean());
        await fixture.FinishRootAsync();

        Assert.AreEqual(0, fixture.Executions.Count);
        Assert.AreEqual(0, fixture.RootExecutions);
        Assert.AreEqual(0, fixture.Views.Count);
        await fixture.Server.Client.AccountReadAsync(new());
        Assert.AreEqual(0, fixture.Server.Requests("thread/resume").Count(frame => frame.GetProperty("params").GetProperty("threadId").GetString() == "child-a"));
        fixture.AssertPassiveViews();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FailedChildResume_ClosesPublishedViewAndReleasesRecoveredTerminals(bool mismatchedIdentity)
    {
        await using var fixture = new CodexNativeChildFixture();
        await fixture.StartAsync();
        var terminalsAtAttachment = 0;
        fixture.BeforeAttached = (view, _, _) =>
        {
            terminalsAtAttachment = ((IAgentBackgroundTaskProvider)view).BackgroundTasks.Count;
            if (mismatchedIdentity) fixture.Server.NativeThreads["child-a"]["sessionId"] = "another-session";
            return Task.CompletedTask;
        };
        fixture.Server.OnRequest = async (server, frame) =>
        {
            if (frame.GetProperty("method").GetString() is not ("thread/backgroundTerminals/list" or "thread/resume")
                || frame.GetProperty("params").GetProperty("threadId").GetString() != "child-a") return false;
            if (frame.GetProperty("method").GetString() == "thread/resume")
            {
                if (mismatchedIdentity) return false;
                await server.ErrorAsync(frame, -32603, "Child resume failed");
            }
            else
                await server.ReplyAsync(frame, new JsonObject { ["data"] = new JsonArray(ScriptedCodexServer.Background("child-terminal")) });
            return true;
        };
        await fixture.AnnounceAsync("child-a", "thread-1", "child-turn");
        var reply = fixture.Server.ToolAsync("failed-resume", "effect", "child-turn", "call_tool", CodexBridgeTests.Call("identify"), "child-a");
        await fixture.Server.ProveChildAsync("thread-1", "turn-1", "child-a");
        Assert.IsFalse((await reply).GetProperty("result").GetProperty("success").GetBoolean());
        var view = await fixture.WaitForViewAsync("child-a");
        Assert.AreEqual(1, terminalsAtAttachment);
        Assert.IsFalse(view.CanControl);
        Assert.AreEqual(0, ((IAgentBackgroundTaskProvider)view).BackgroundTasks.Count);
        Assert.AreEqual(0, fixture.Executions.Count);
        Assert.AreEqual(0, fixture.RootExecutions);
        await fixture.FinishRootAsync();
        await fixture.Server.Client.AccountReadAsync(new());
        Assert.IsFalse(fixture.Core.Executor.HasRetainedWork);
        fixture.AssertPassiveViews();
    }

    [TestMethod]
    public async Task FailedChildCheckpoint_PreventsNativeResumeHostAttachmentAndToolEffects()
    {
        await using var fixture = new CodexNativeChildFixture();
        await fixture.StartAsync(beforeState: state => state.SessionId == "session" ? Task.CompletedTask : throw new IOException("child checkpoint failed"));
        await fixture.AnnounceAsync("child-a", "thread-1", "child-turn");
        var reply = fixture.Server.ToolAsync("uncommitted-call", "effect", "child-turn", "call_tool", CodexBridgeTests.Call("identify"), "child-a");
        await fixture.Server.ProveChildAsync("thread-1", "turn-1", "child-a");
        Assert.IsFalse((await reply).GetProperty("result").GetProperty("success").GetBoolean());
        await fixture.FinishRootAsync();

        Assert.AreEqual(0, fixture.Executions.Count);
        Assert.AreEqual(0, fixture.Views.Count);
        Assert.AreEqual(0, fixture.Server.Requests("thread/resume").Count(frame => frame.GetProperty("params").GetProperty("threadId").GetString() == "child-a"));
        var summary = await fixture.WaitForSummaryAsync("child-a");
        Assert.AreEqual("turn-1", summary.NativeBinding!.ParentTurnId);
        Assert.IsNull(await fixture.Core.Store.GetStateAsync(summary.SessionId));
        Assert.AreEqual(0, (await fixture.Core.Store.ReadEventsAsync(summary.SessionId)).OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.toolMessage"));
        fixture.AssertPassiveViews();
    }
}

internal sealed class CodexNativeChildFixture : IAsyncDisposable
{
    internal CodexReviewCoreFixture Core { get; } = new();
    internal ScriptedCodexServer Server => Core.Server;
    internal ConcurrentDictionary<string, IAgentNativeSessionView> Views { get; } = new(StringComparer.Ordinal);
    internal ConcurrentDictionary<string, int> Executions { get; } = new(StringComparer.Ordinal);
    internal ConcurrentQueue<AgentPermissionRequest> Permissions { get; } = new();
    internal ConcurrentQueue<AgentNativeSessionBinding> Prepared { get; } = new();
    internal Func<AgentNativeSessionBinding, CancellationToken, Task>? BeforePrepare { get; set; }
    internal Func<IAgentSession, AgentSessionSummary, CancellationToken, Task>? BeforeAttached { get; set; }
    internal AgentPermissionRequestHandler? Permission { get; set; }
    internal AgentUserInputRequestHandler? Input { get; set; }
    internal AgentSecretMasker? SecretMasker { get; set; }
    internal Func<AgentNativeSessionBinding, IReadOnlyList<AgentToolDefinition>>? ToolFactory { get; set; }
    internal AgentNativeChildHost Host { get; }
    internal int RootExecutions { get; private set; }
    internal int RootPermissions { get; private set; }
    internal Task<AgentRunId> RootSending { get; private set; } = null!;
    private byte[] _image = [];
    private bool _rootFinished;

    internal CodexNativeChildFixture(Func<AgentNativeSessionBinding, AgentRunId, CancellationToken, Task<AgentSessionCreateOptions>>? prepareTurn = null)
        => Host = new() { PrepareAsync = PrepareAsync, PrepareTurnAsync = prepareTurn, AttachedAsync = AttachedAsync };
    internal string ChildPath(string thread) => System.IO.Path.Combine(Core.Path, thread);
    internal async Task StartAsync(Func<AgentSessionState, Task>? beforeState = null, TimeSpan? controlTimeout = null, Func<IReadOnlyList<AgentEvent>, Task>? beforeAppend = null, Func<IReadOnlyList<AgentEvent>, bool>? failAppend = null)
    {
        using var bitmap = new SKBitmap(1, 1);
        bitmap.Erase(SKColors.Red);
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        _image = encoded.ToArray();
        Core.Factory.Configure = server => server.OnTurn = (fake, _, turn) => fake.ItemAsync("item/started", turn, ScriptedCodexServer.Command("root-barrier", "inProgress"));
        await Core.CreateAsync(before: beforeAppend, fail: failAppend, beforeState: beforeState, controlTimeout: controlTimeout, nativeChildren: Host, secretMasker: SecretMasker,
            tools: [CodexBridgeTests.Tool("identify", (_, _) => { RootExecutions++; return Task.FromResult(CodexBridgeTests.Result("root context")); })],
            permission: (_, _) => { RootPermissions++; return Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)); });
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = Core.Session.Subscribe(item => { if (item is AgentActivityEvent { Kind: AgentActivityKind.ToolCall, Phase: AgentActivityPhase.Started }) started.TrySetResult(); });
        RootSending = Core.Session.SendAsync(new() { Input = AgentInput.Text("root starts native children") });
        await started.Task.WithinAsync(TestTime.Seconds(5));
    }
    internal async Task AnnounceAsync(string child, string parent, string turn)
    {
        Directory.CreateDirectory(ChildPath(child));
        Server.DescribeChild(child, parent, ChildPath(child));
        await Server.StartChildThreadAsync(child);
        await Server.StartNativeTurnAsync(turn, child);
    }
    internal async Task AttachAsync(string child, string parent, string parentTurn, string turn)
    {
        await AnnounceAsync(child, parent, turn);
        await Server.ProveChildAsync(parent, parentTurn, child);
        await WaitForViewAsync(child);
    }
    internal async Task<IAgentNativeSessionView> WaitForViewAsync(string child)
    {
        using var deadline = new CancellationTokenSource(TestTime.Seconds(5));
        while (!Views.TryGetValue(child, out _)) await Task.Delay(1, deadline.Token);
        return Views[child];
    }
    internal async Task<AgentSessionSummary> WaitForSummaryAsync(string child)
    {
        using var deadline = new CancellationTokenSource(TestTime.Seconds(5));
        while (true)
        {
            await foreach (var summary in Core.Store.ListSessionSummariesAsync(deadline.Token)) if (summary.NativeBinding?.ThreadId == child) return summary;
            await Task.Delay(1, deadline.Token);
        }
    }
    internal async Task<JsonElement> WaitForBindingAsync(string child)
    {
        using var deadline = new CancellationTokenSource(TestTime.Seconds(5));
        while (true)
        {
            var state = await Core.Store.GetStateAsync(Core.Session.SessionId, deadline.Token);
            if (state?.ProviderState is { } provider && provider.TryGetProperty("Children", out var bindings))
                foreach (var binding in bindings.EnumerateArray()) if (binding.GetProperty("ThreadId").GetString() == child) return binding.Clone();
            await Task.Delay(1, deadline.Token);
        }
    }
    internal async Task<IReadOnlyList<AgentEvent>> WaitForHistoryAsync(IAgentSession view, Func<IReadOnlyList<AgentEvent>, bool> ready)
    {
        using var deadline = new CancellationTokenSource(TestTime.Seconds(5));
        while (true)
        {
            var history = await view.GetHistoryAsync(deadline.Token);
            if (ready(history)) return history;
            await Task.Delay(1, deadline.Token);
        }
    }
    internal async Task FinishChildAsync(string child, string turn, string text, ScriptedCodexServer? server = null)
    {
        await (server ?? Server).TextTurnAsync(turn, text, child);
        await WaitForHistoryAsync(Views[child], history => history.OfType<AgentContentCompletedEvent>().Any(item => item.Kind == AgentContentKind.Assistant && item.Content == text));
    }
    internal async Task FinishRootAsync(ScriptedCodexServer? server = null)
    {
        if (_rootFinished) return;
        _rootFinished = true;
        await (server ?? Server).ItemAsync("item/completed", "turn-1", ScriptedCodexServer.Command("root-barrier", "completed", "root observed output"));
        await (server ?? Server).TextTurnAsync("turn-1", "root complete");
        await RootSending.WithinAsync(TestTime.Seconds(5));
    }
    internal void AssertPassiveViews()
    {
        Assert.AreEqual(1, Core.Factory.Connections.Count);
        Assert.AreEqual(1, Server.Requests("thread/start").Length);
        Assert.AreEqual(1, Server.Requests("turn/start").Length);
        Assert.AreEqual(0, Server.Requests("turn/steer").Length);
        Assert.AreEqual(0, Server.Requests("thread/compact/start").Length);
    }
    private async Task<AgentSessionCreateOptions> PrepareAsync(AgentNativeSessionBinding binding, CancellationToken token)
    {
        Prepared.Enqueue(binding);
        if (BeforePrepare is { } before) await before(binding, token);
        return new()
        {
            SessionId = binding.SessionId, ProviderKey = binding.ProviderKey, WorkingDirectory = binding.WorkingDirectory, NativeChildren = Host,
            Tools = ToolFactory?.Invoke(binding) ?? [CodexBridgeTests.Tool("identify", async (call, _) => { await AssertChildInvocationAsync(binding, call); return CodexBridgeTests.Result("child:" + binding.ThreadId); }),
                CodexBridgeTests.Tool("images", async (call, _) =>
                {
                    await AssertChildInvocationAsync(binding, call);
                    var path = System.IO.Path.Combine(binding.WorkingDirectory, "child-image.png");
                    await File.WriteAllBytesAsync(path, _image);
                    return new(true, [new AgentToolResultItem.Image(Convert.ToBase64String(_image), "image/png"), new AgentToolResultItem.LocalImage(path, "image/png")]);
                })],
            OnPermissionRequest = (request, ct) => { Permissions.Enqueue(request); return Permission is { } permission ? permission(request, ct) : Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)); },
            OnUserInputRequest = Input,
        };
    }
    private async Task AssertChildInvocationAsync(AgentNativeSessionBinding binding, AgentToolInvocation call)
    {
        Assert.AreEqual(binding.SessionId, call.SessionId);
        StringAssert.StartsWith(call.ToolCallId, "codex:" + binding.ThreadId + ":");
        var summary = await Core.Store.GetSessionSummaryAsync(call.SessionId);
        Assert.IsNotNull(summary?.NativeBinding);
        Assert.AreEqual(binding, summary.NativeBinding);
        Assert.AreEqual(binding.WorkingDirectory, summary.ExecutionDirectory);
        Assert.IsNotNull(binding.ParentTurnId);
        Executions.AddOrUpdate(binding.ThreadId, 1, static (_, count) => count + 1);
    }
    private async Task AttachedAsync(IAgentSession view, AgentSessionSummary summary, CancellationToken token)
    {
        if (BeforeAttached is { } before) await before(view, summary, token);
        var child = (IAgentNativeSessionView)view;
        Assert.AreEqual(summary.SessionId, child.SessionId);
        Assert.AreEqual(summary.NativeBinding, child.Binding);
        Assert.IsTrue(Views.TryAdd(child.Binding.ThreadId, child));
    }
    public async ValueTask DisposeAsync()
    {
        foreach (var view in Views.Values) await view.DisposeAsync();
        await Core.DisposeAsync();
    }
}
