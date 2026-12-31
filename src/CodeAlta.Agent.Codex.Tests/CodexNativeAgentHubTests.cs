using System.Text.Json.Nodes;
using CodeAlta.Agent.Runtime;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Agent.Codex.Tests;

[TestClass]
public sealed class CodexNativeAgentHubTests
{
    [TestMethod]
    public async Task NativeChildAndWarmRootReattachment_ShareTheOriginalRuntimeThroughParentRetirement()
    {
        await using var fixture = new CodexAgentHubFixture();
        var childAttached = new TaskCompletionSource<IAgentNativeSessionView>(TaskCreationOptions.RunContinuationsAsynchronously);
        var executions = 0;
        var host = new AgentNativeChildHost
        {
            PrepareAsync = (binding, _) =>
            {
                using var rootRetirement = fixture.Protection.TryReserveRetirement(binding.RootSessionId);
                using var childRetirement = fixture.Protection.TryReserveRetirement(binding.SessionId);
                Assert.IsNull(rootRetirement);
                Assert.IsNull(childRetirement, "Admission must precede child context preparation and journal creation.");
                return Task.FromResult(new AgentSessionCreateOptions
                {
                    SessionId = binding.SessionId, ProviderKey = binding.ProviderKey, WorkingDirectory = binding.WorkingDirectory,
                    OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.Deny)),
                    Tools = [CodexBridgeTests.Tool("identify", (invocation, _) =>
                    {
                        Assert.AreEqual(binding.SessionId, invocation.SessionId);
                        StringAssert.StartsWith(invocation.ToolCallId, "codex:" + binding.ThreadId + ":child-turn:");
                        executions++;
                        return Task.FromResult(CodexBridgeTests.Result("original child owner"));
                    })],
                });
            },
            AttachedAsync = (session, _, _) => { childAttached.TrySetResult((IAgentNativeSessionView)session); return Task.CompletedTask; },
        };
        var root = await fixture.StartBackgroundSessionAsync(nativeChildren: host);
        var original = fixture.Server;
        original.DescribeChild("hub-child", "thread-1", System.IO.Path.Combine(fixture.Path, "child-workspace"));
        await original.StartChildThreadAsync("hub-child");
        await original.StartNativeTurnAsync("child-turn", "hub-child");
        await original.ProveChildAsync("thread-1", "turn-1", "hub-child");
        var view = await childAttached.Task.WithinAsync(TestTime.Seconds(5));
        Assert.AreEqual(System.IO.Path.Combine(fixture.Path, "child-workspace"), view.WorkspacePath);
        var child = await fixture.Hub.ResumeSessionAsync(view.SessionId, new() { ProviderKey = "codex-server", NativeChildren = host, OnPermissionRequest = DenyAsync });
        var before = await original.ToolAsync("before-retirement", "before", "child-turn", "call_tool", CodexBridgeTests.Call("identify"), "hub-child");
        Assert.AreEqual("original child owner", CodexBridgeTests.Output(before));

        await fixture.Hub.StopSessionAsync(root.HandleId).WithinAsync(TestTime.Seconds(3));
        await original.Client.AccountReadAsync(new());
        var warm = await fixture.Hub.ResumeSessionAsync(root.SessionId, new()
        {
            ProviderKey = "codex-server", WorkingDirectory = fixture.Path, Model = "test-model", NativeChildren = host,
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.Deny)),
        }).WithinAsync(TestTime.Seconds(5));
        Assert.AreNotEqual(root.HandleId, warm.HandleId);
        Assert.AreEqual(child.HandleId, (await fixture.Hub.ResumeSessionAsync(view.SessionId, new() { ProviderKey = "codex-server", NativeChildren = host, OnPermissionRequest = DenyAsync })).HandleId);
        Assert.AreEqual(view.Binding.RootOwnerId, (await fixture.Store.GetStateAsync(root.SessionId))!.ProviderState!.Value.GetProperty("OwnerId").GetString());
        await fixture.Hub.StopSessionAsync(warm.HandleId).WithinAsync(TestTime.Seconds(3));
        var after = await original.ToolAsync("after-retirement", "after", "child-turn", "call_tool", CodexBridgeTests.Call("identify"), "hub-child");
        Assert.AreEqual("original child owner", CodexBridgeTests.Output(after));
        await original.TextTurnAsync("child-turn", "child survives warm root retirement", "hub-child");
        var childHistory = await WaitForHistoryAsync(fixture, view.SessionId, history => history.OfType<AgentContentCompletedEvent>().Any(item => item.Content == "child survives warm root retirement"));
        await fixture.Hub.StopSessionAsync(child.HandleId).WithinAsync(TestTime.Seconds(3));
        await original.Client.AccountReadAsync(new());
        using (var rootRetirement = fixture.Protection.TryReserveRetirement(root.SessionId)) Assert.IsNull(rootRetirement);
        using (var childRetirement = fixture.Protection.TryReserveRetirement(child.SessionId)) Assert.IsNull(childRetirement);
        await original.NotifyAsync("item/commandExecution/outputDelta", new JsonObject { ["threadId"] = "thread-1", ["turnId"] = "turn-1", ["itemId"] = "background-origin", ["delta"] = "original owner late output" });
        var final = ScriptedCodexServer.Command("background-origin", "completed", "original owner final");
        final["processId"] = "retained-process";
        await original.ItemAsync("item/completed", "turn-1", final);
        original.BackgroundTerminals.Clear();
        var rootHistory = await fixture.WaitForFinalAsync();

        Assert.AreEqual(2, executions);
        Assert.AreEqual(0, fixture.HostExecutions);
        Assert.AreEqual(2, childHistory.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.toolMessage"));
        Assert.AreEqual(0, childHistory.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.userMessage"));
        Assert.AreEqual(1, rootHistory.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.userMessage"));
        Assert.AreEqual(1, rootHistory.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.toolMessage"));
        Assert.AreEqual(1, rootHistory.OfType<AgentContentCompletedEvent>().Count(item => item.ContentId == "codex:thread-1:turn-1:background-origin:background:completed"));
        Assert.AreEqual(1, fixture.ProviderRuntimeCount);
        Assert.AreEqual(1, fixture.Factory.Connections.Count);
        Assert.AreEqual(1, original.Requests("thread/start").Length);
        Assert.AreEqual(1, original.Requests("turn/start").Length);
        Assert.AreEqual(0, original.Requests("turn/steer").Length);
        Assert.AreEqual(0, original.Requests("thread/inject_items").Length);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OriginalProviderKeyWithChangedType_OpensTheNativeJournalWithoutCreatingTheReplacementRuntime(bool locked)
    {
        await using var fixture = new CodexAgentHubFixture();
        var childAttached = new TaskCompletionSource<IAgentNativeSessionView>(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new AgentNativeChildHost
        {
            PrepareAsync = (binding, _) => Task.FromResult(new AgentSessionCreateOptions { SessionId = binding.SessionId, ProviderKey = binding.ProviderKey, WorkingDirectory = binding.WorkingDirectory, OnPermissionRequest = DenyAsync }),
            AttachedAsync = (session, _, _) => { childAttached.TrySetResult((IAgentNativeSessionView)session); return Task.CompletedTask; },
        };
        await fixture.StartBackgroundSessionAsync(nativeChildren: host);
        var original = fixture.Server;
        original.DescribeChild("saved-child", "thread-1", System.IO.Path.Combine(fixture.Path, "saved-child"));
        await original.StartChildThreadAsync("saved-child");
        await original.StartNativeTurnAsync("saved-turn", "saved-child");
        await original.ProveChildAsync("thread-1", "turn-1", "saved-child");
        var view = await childAttached.Task.WithinAsync(TestTime.Seconds(5));
        await original.TextTurnAsync("saved-turn", "durable native child answer", "saved-child");
        await WaitForHistoryAsync(fixture, view.SessionId, history => history.OfType<AgentContentCompletedEvent>().Any(item => item.Content == "durable native child answer"));
        await fixture.Hub.DisposeAsync().AsTask().WithinAsync(TestTime.Seconds(5));
        var creations = 0;
        await using var registry = new ModelProviderRegistry();
        if (locked)
            registry.RegisterWaiting(new(new("codex-server"), "Locked replacement", "openai-responses") { WaitsFor = "vault" },
                _ => throw new AssertFailedException("Opening a journal must not ask the replacement provider to unlock its vault."));
        else
            registry.RegisterOrReplace(new(new("codex-server"), "Changed original key", "openai-responses"), () => { creations++; throw new AssertFailedException("A changed provider type cannot own a saved native child."); });
        var protection = new SessionRetentionProtection();
        protection.SealParticipants(["fixture"]);
        Assert.IsTrue(protection.Publish("fixture", [], true));
        await using var fresh = new AgentHub(registry, fixture.Path, null, protection);
        using (var retirement = protection.TryReserveRetirement(view.SessionId))
        {
            Assert.IsNotNull(retirement);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => fresh.ResumeSessionAsync(view.SessionId, new() { ProviderKey = "codex-server", OnPermissionRequest = DenyAsync }));
        }
        using (var rootRetirement = protection.TryReserveRetirement(view.Binding.RootSessionId))
        {
            Assert.IsNotNull(rootRetirement);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => fresh.ResumeSessionAsync(view.SessionId, new() { ProviderKey = "codex-server", OnPermissionRequest = DenyAsync }));
        }

        var recovered = await fresh.ResumeSessionAsync(view.SessionId, new() { ProviderKey = "codex-server", OnPermissionRequest = DenyAsync });
        var history = await fresh.GetSessionHistoryAsync(recovered.HandleId);

        using (var rootRetirement = protection.TryReserveRetirement(view.Binding.RootSessionId)) Assert.IsNull(rootRetirement);
        using (var childRetirement = protection.TryReserveRetirement(view.SessionId)) Assert.IsNull(childRetirement);
        Assert.AreEqual(1, history.OfType<AgentContentCompletedEvent>().Count(item => item.Content == "durable native child answer"));
        Assert.AreEqual(view.Binding, (await fixture.Store.GetSessionSummaryAsync(recovered.SessionId))!.NativeBinding);
        await Assert.ThrowsExactlyAsync<NotSupportedException>(() => fresh.RunAsync(recovered.HandleId, new() { Input = AgentInput.Text("cannot prompt a journal view") }));
        Assert.AreEqual(0, creations);
        Assert.AreEqual(1, fixture.ProviderRuntimeCount);
        Assert.AreEqual(1, fixture.Factory.Connections.Count);
        Assert.AreEqual(1, original.Requests("thread/start").Length);
        Assert.AreEqual(1, original.Requests("turn/start").Length);
        await fresh.StopSessionAsync(recovered.HandleId);
        using var releasedRoot = protection.TryReserveRetirement(view.Binding.RootSessionId);
        using var releasedChild = protection.TryReserveRetirement(view.SessionId);
        Assert.IsNotNull(releasedRoot);
        Assert.IsNotNull(releasedChild);
    }

    private static async Task<IReadOnlyList<AgentEvent>> WaitForHistoryAsync(CodexAgentHubFixture fixture, string sessionId, Func<IReadOnlyList<AgentEvent>, bool> complete)
    {
        using var deadline = new CancellationTokenSource(TestTime.Seconds(5));
        while (true)
        {
            var history = await fixture.Store.ReadEventsAsync(sessionId, deadline.Token);
            if (complete(history)) return history;
            await Task.Delay(1, deadline.Token);
        }
    }

    private static Task<AgentPermissionDecision> DenyAsync(AgentPermissionRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.Deny));
}
