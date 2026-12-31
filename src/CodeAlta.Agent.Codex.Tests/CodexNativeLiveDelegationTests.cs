using CodeAlta.Agent.Runtime;

namespace CodeAlta.Agent.Codex.Tests;

/// <summary>Opt-in mixed native and ordinary CodeAlta session ownership through the real runtime.</summary>
[TestClass]
[DoNotParallelize]
public sealed class CodexNativeLiveDelegationTests
{
    [TestMethod]
    [TestCategory("CodexLive")]
    public async Task MixedDelegation_CliChildSharesItsOwnerAndCodeAltaDelegateOwnsAnEditableRuntime()
    {
        CodexNativeLiveFixture? live = null;
        var attached = new TaskCompletionSource<IAgentNativeSessionView>(TaskCreationOptions.RunContinuationsAsynchronously);
        var childEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var childCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ordinaryCompleted = new TaskCompletionSource<IAgentSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRoot = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var childProofs = 0;
        var childGates = 0;
        var ordinaryProofs = 0;
        var delegates = 0;
        var childNonce = "child-proof-" + Guid.NewGuid().ToString("N");
        var ordinaryNonce = "ordinary-proof-" + Guid.NewGuid().ToString("N");
        var host = new AgentNativeChildHost
        {
            PrepareAsync = (binding, _) => Task.FromResult(new AgentSessionCreateOptions
            {
                SessionId = binding.SessionId, ProviderKey = binding.ProviderKey, Model = live!.Settings.Model, WorkingDirectory = binding.WorkingDirectory,
                ReasoningEffort = AgentReasoningEffort.Low, InstructionsAlreadyComposed = true,
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.Deny)),
                Tools =
                [
                    CodexNativeLiveFixture.Tool("live_child_proof", "Returns a child-owned acceptance token.", (invocation, _) =>
                    {
                        Assert.AreEqual(binding.SessionId, invocation.SessionId);
                        StringAssert.StartsWith(invocation.ToolCallId, "codex:" + binding.ThreadId + ":");
                        Interlocked.Increment(ref childProofs);
                        Console.WriteLine("Live mixed stage: owned child proof invoked.");
                        return Task.FromResult(CodexNativeLiveFixture.Result(childNonce));
                    }),
                    CodexNativeLiveFixture.Tool("live_child_gate", "Waits until the original child turn is stopped by its owner.", async (invocation, token) =>
                    {
                        Assert.AreEqual(binding.SessionId, invocation.SessionId);
                        Interlocked.Increment(ref childGates);
                        Console.WriteLine("Live mixed stage: owned child gate entered.");
                        childEntered.TrySetResult();
                        try { await Task.Delay(Timeout.Infinite, token); }
                        finally { if (token.IsCancellationRequested) childCanceled.TrySetResult(); }
                        return CodexNativeLiveFixture.Result("unreachable");
                    }),
                ],
            }),
            AttachedAsync = (session, summary, _) =>
            {
                Assert.IsNotNull(summary.NativeBinding);
                var view = (IAgentNativeSessionView)session;
                live!.Observe(view);
                Console.WriteLine("Live mixed stage: original native child attached.");
                attached.TrySetResult(view);
                return Task.CompletedTask;
            },
        };
        var alta = CodexNativeLiveFixture.Tool("alta", "Create an ordinary CodeAlta delegate using args [test, delegate].", async (invocation, token) =>
        {
            Assert.AreEqual(live!.Session.SessionId, invocation.SessionId);
            CollectionAssert.AreEqual(new[] { "test", "delegate" }, invocation.Arguments.GetProperty("args").EnumerateArray().Select(value => value.GetString()).ToArray());
            Interlocked.Increment(ref delegates);
            await childEntered.Task.WaitAsync(token);
            var runtime = live.CreateDelegateRuntime();
            var workspace = Path.Combine(live.Root, "ordinary-workspace");
            Directory.CreateDirectory(workspace);
            var session = await runtime.CreateSessionAsync(new()
            {
                ProviderKey = "native-live", Model = live.Settings.Model, WorkingDirectory = workspace, ParentSessionId = live.Session.SessionId,
                CreatedBySessionId = live.Session.SessionId, ReasoningEffort = AgentReasoningEffort.Low, InstructionsAlreadyComposed = true,
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.Deny)),
                Tools = [CodexNativeLiveFixture.Tool("live_ordinary_proof", "Returns an ordinary delegate's acceptance token.", (call, _) =>
                {
                    Assert.AreNotEqual(live.Session.SessionId, call.SessionId);
                    Interlocked.Increment(ref ordinaryProofs);
                    return Task.FromResult(CodexNativeLiveFixture.Result(ordinaryNonce));
                })],
            }, token);
            live.Observe(session);
            Console.WriteLine("Live mixed stage: ordinary delegate created on separate runtime.");
            await session.SendAsync(new() { Input = AgentInput.Text("Discover live_ordinary_proof and call it exactly once through codealta call_tool. Answer with its actual returned token. Do not use native delegation or commands."), SourceSessionId = live.Session.SessionId }, token);
            ordinaryCompleted.TrySetResult(session);
            Console.WriteLine("Live mixed stage: ordinary delegate completed.");
            await releaseRoot.Task.WaitAsync(token);
            return CodexNativeLiveFixture.Result(CodexNativeLiveFixture.LastAnswer(await session.GetHistoryAsync(token)));
        }, "{\"type\":\"object\",\"properties\":{\"args\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}}},\"required\":[\"args\"]}");
        live = await CodexNativeLiveFixture.StartAsync([alta], children: host);
        await using var owned = live;
        var sending = live.SendAsync("Perform this mixed-delegation acceptance in the exact order below. Your FIRST tool call must be the native V2 tool collaboration.spawn_agent with task_name=\"native_acceptance\", fork_turns=\"none\", and message=\"Use your own child-scoped codealta.list_tools with prefix live_child_. Call live_child_proof exactly once through codealta.call_tool with arguments {}. Then call live_child_gate exactly once through codealta.call_tool with arguments {} and wait for its result. Never ask the parent to execute these tools.\". Omit model and reasoning_effort to inherit them. Create exactly one native child. Only AFTER collaboration.spawn_agent returns may you call codealta.alta with args [\"test\",\"delegate\"] exactly once to create the separate ordinary CodeAlta delegate. Do not substitute an alta command for the native spawn, call wait/wait_agent, interrupt or close the child, or invoke its tools from the parent. The host will stop the native child independently. When codealta.alta returns, answer with the ordinary delegate's actual token and finish.");
        var view = await attached.Task.WaitAsync(live.Token);
        await childEntered.Task.WaitAsync(live.Token);
        var ordinary = await ordinaryCompleted.Task.WaitAsync(live.Token);
        try
        {
            var root = await live.StateAsync();
            var childSummary = await live.Store.GetSessionSummaryAsync(view.SessionId, live.Token);
            var ordinarySummary = await live.Store.GetSessionSummaryAsync(ordinary.SessionId, live.Token);
            var ordinaryState = await live.Store.GetStateAsync(ordinary.SessionId, live.Token);
            Assert.IsNotNull(childSummary);
            Assert.IsNotNull(ordinarySummary);
            Assert.IsNotNull(ordinaryState);
            Assert.AreEqual(view.Binding, childSummary.NativeBinding);
            Assert.AreEqual(root.ProviderSessionId, view.Binding.RootThreadId);
            Assert.AreEqual(live.Session.SessionId, view.Binding.ParentSessionId);
            Assert.IsFalse(string.IsNullOrWhiteSpace(view.Binding.ParentTurnId));
            Assert.AreEqual(live.Session.SessionId, ordinarySummary.ParentSessionId);
            Assert.IsNull(ordinarySummary.NativeBinding, "A CodeAlta-created delegate remains an ordinary editable session.");
            Assert.AreNotEqual(root.ProviderState!.Value.GetProperty("OwnerId").GetString(), ordinaryState.ProviderState!.Value.GetProperty("OwnerId").GetString());
            Assert.AreNotEqual(root.ProviderSessionId, ordinaryState.ProviderSessionId);
            Assert.AreEqual(2, live.Processes.Count, "The native child shares the root process; the ordinary delegate owns a separate runtime/process.");
            Assert.AreEqual(1, delegates);
            Assert.AreEqual(1, childProofs);
            Assert.AreEqual(1, childGates);
            Assert.AreEqual(1, ordinaryProofs);
            var childHistory = await view.GetHistoryAsync(live.Token);
            Assert.IsTrue(childHistory.All(item => item.SessionId == view.SessionId));
            Assert.AreEqual(1, childHistory.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.toolMessage" && item.Raw.GetRawText().Contains(childNonce, StringComparison.Ordinal)));
            StringAssert.Contains(CodexNativeLiveFixture.LastAnswer(await ordinary.GetHistoryAsync(live.Token)), ordinaryNonce);
            await ordinary.SendAsync(new() { Input = AgentInput.Text("Reply precisely ordinary-editable without using tools.") }, live.Token);
            StringAssert.Contains(CodexNativeLiveFixture.LastAnswer(await ordinary.GetHistoryAsync(live.Token)), "ordinary-editable");

            var childRun = childHistory.OfType<AgentActivityEvent>().Last(item => item.Kind == AgentActivityKind.Turn && item.Phase == AgentActivityPhase.Started).RunId!.Value;
            await Assert.ThrowsExactlyAsync<NotSupportedException>(() => view.SendAsync(new() { Input = AgentInput.Text("forbidden child prompt") }, live.Token));
            await Assert.ThrowsExactlyAsync<NotSupportedException>(() => view.SteerAsync(new() { Input = AgentInput.Text("forbidden child steer"), ExpectedRunId = childRun }, live.Token));
            await Assert.ThrowsExactlyAsync<NotSupportedException>(() => view.CompactAsync(live.Token));
            var controls = (IAgentTargetedAbortProvider)view;
            Assert.AreEqual(AgentTargetedAbortOutcome.TargetNotActive, await controls.AbortRunAsync(new("foreign-run"), live.Token));
            Assert.IsFalse(childCanceled.Task.IsCompleted);
            Assert.AreEqual(AgentTargetedAbortOutcome.CancellationSignalled, await controls.AbortRunAsync(childRun, live.Token));
            await childCanceled.Task.WaitAsync(live.Token);
            Console.WriteLine("Live mixed stage: exact child stop canceled its owned gate.");
            await live.WaitAsync(() => live.Events.OfType<AgentActivityEvent>().Any(item => item.SessionId == view.SessionId && item.RunId == childRun && item.Kind == AgentActivityKind.Turn && item.Phase == AgentActivityPhase.Canceled), "The native child's targeted stop did not settle its own run.");
            Assert.AreEqual(1, childProofs);
            Assert.AreEqual(1, ordinaryProofs);
        }
        finally { releaseRoot.TrySetResult(); }
        await sending;
        Console.WriteLine("Live mixed stage: root completed.");
        Assert.AreEqual(2, live.Processes.Count);
        Assert.AreEqual(1, delegates);
        Assert.AreEqual(1, childProofs);
        Assert.AreEqual(1, ordinaryProofs);
        Assert.IsFalse(live.Events.OfType<AgentErrorEvent>().Any(item => item.SessionId == live.Session.SessionId));
        Assert.AreEqual(1, (await live.Session.GetHistoryAsync(live.Token)).OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.userMessage"));
    }
}
