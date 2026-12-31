using System.Collections.Concurrent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Codex;

namespace CodeAlta.Agent.Codex.Tests;

/// <summary>Opt-in acceptance against Codex CLI 0.180.0 and a parent-prepared isolated profile.</summary>
[TestClass]
[DoNotParallelize]
public sealed class CodexNativeLiveTests
{
    [TestMethod]
    [TestCategory("CodexLive")]
    public async Task Probe_ModelAccountAndUsageUseTheIsolatedProfileWithoutCreatingCodingThreads()
    {
        var settings = CodexNativeLiveSettings.Require(turns: false);
        using var deadline = new CancellationTokenSource(TestTime.Minutes(1));
        await settings.VerifyVersionAsync(deadline.Token);
        var processes = new ConcurrentQueue<CodexProcessOptions>();
        var options = settings.Options(async (process, token) => { processes.Enqueue(process); return await CodexNativeLiveSettings.ConnectAsync(process, token); });
        var before = await ListThreadsAsync(settings, deadline.Token);
        await using var runtime = new CodexModelProviderRuntime(options);

        var probe = await runtime.ProbeAsync(deadline.Token);
        var models = await runtime.ListModelsAsync(runtime.RuntimeDescriptor, deadline.Token);
        var usage = await CodexNativeAccountUsage.ReadAsync(options, deadline.Token);
        var after = await ListThreadsAsync(settings, deadline.Token);

        if (probe.ErrorCategory == "codex-app-server-signed-out") Assert.Inconclusive("The parent-prepared isolated CLI profile is signed out.");
        Assert.AreEqual(ModelProviderAvailability.Ready, probe.Availability);
        Assert.IsTrue(models.Count > 0);
        if (settings.Model is { } model) Assert.IsTrue(models.Any(item => item.Id == model), "The explicitly selected model must exist in the actual native catalog.");
        Assert.AreEqual(AgentSubscriptionUsageReading.Ok, usage.Status);
        Assert.IsNotNull(usage.Usage);
        Assert.IsTrue(usage.Usage.Limits.Count > 0);
        CollectionAssert.AreEquivalent(before, after, "Inspection must create no native coding thread.");
        Assert.AreEqual(3, processes.Count);
        Assert.IsTrue(processes.All(process => process.CodexHome == settings.Home && process.WorkingDirectory is null && !process.EnableMultiAgentV2));
    }

    [TestMethod]
    [TestCategory("CodexLive")]
    public async Task Coding_NativeToolsReadFixAndExecuteTheTaskFileWithoutHostExecution()
    {
        var hostExecutions = 0;
        await using var live = await CodexNativeLiveFixture.StartAsync([CodexNativeLiveFixture.Tool("codex_native", "Native tools must not execute this host handler.", (_, _) =>
        {
            Interlocked.Increment(ref hostExecutions);
            return Task.FromResult(CodexNativeLiveFixture.Result("wrong host execution"));
        })]);
        var original = "def add(left, right):\n    return left - right\n";
        await File.WriteAllTextAsync(Path.Combine(live.Workspace, "calculator.py"), original, live.Token);
        var nonce = "native-run-" + Guid.NewGuid().ToString("N");

        var run = await live.SendAsync($"Read calculator.py with native tools. Fix only its incorrect subtraction so add(20, 22) equals 42. Then execute python3 -c \"from calculator import add; assert add(20,22)==42; print('{nonce}')\" with your native command tool. Do not call codealta tools. End with a brief result.");

        Assert.AreEqual("def add(left, right):\n    return left + right\n", await File.ReadAllTextAsync(Path.Combine(live.Workspace, "calculator.py"), live.Token));
        Assert.AreEqual(0, hostExecutions);
        var history = await live.Session.GetHistoryAsync(live.Token);
        Assert.IsTrue(history.OfType<AgentContentCompletedEvent>().Any(item => item.Kind == AgentContentKind.ToolOutput && item.RunId == run && item.Content.Contains(nonce, StringComparison.Ordinal)), "The nonce must occur in observed native command output.");
        Assert.IsTrue(history.OfType<AgentActivityEvent>().Any(item => item.Name == "codex_native" && item.Phase == AgentActivityPhase.Completed && item.RunId == run));
        Assert.IsFalse(history.OfType<AgentErrorEvent>().Any());
        var state = await live.StateAsync();
        Assert.IsNotNull(state.ProviderSessionId);
        Assert.IsTrue(state.ProviderState!.Value.GetProperty("BootstrapAcknowledged").GetBoolean());
        Assert.IsFalse(live.Processes.Single().EnableMultiAgentV2);
        Assert.IsTrue(live.Processes.Single().DisableAgents, "Without a child host the native session must disable delegation.");
        Assert.AreEqual(live.Workspace, live.Processes.Single().WorkingDirectory);
        Assert.AreEqual(live.Settings.Home, live.Processes.Single().CodexHome);
    }

    [TestMethod]
    [TestCategory("CodexLive")]
    public async Task Bridge_ActivationAddsTheCurrentRunToolAndInvokesItsObservedHandlerOnce()
    {
        AgentRunTools? activatedRegistry = null;
        var activations = 0;
        var executions = 0;
        var nonce = "bridge-result-" + Guid.NewGuid().ToString("N");
        var secret = CodexNativeLiveFixture.Tool("live_secret", "Returns the acceptance token, available only after activation.", (invocation, _) =>
        {
            Assert.AreSame(activatedRegistry, invocation.RunTools);
            Interlocked.Increment(ref executions);
            return Task.FromResult(CodexNativeLiveFixture.Result(nonce));
        });
        var activate = CodexNativeLiveFixture.Tool("alta", "Activate the live acceptance tools with args [test, activate].", (invocation, _) =>
        {
            CollectionAssert.AreEqual(new[] { "test", "activate" }, invocation.Arguments.GetProperty("args").EnumerateArray().Select(item => item.GetString()).ToArray());
            Interlocked.Increment(ref activations);
            activatedRegistry = invocation.RunTools;
            Assert.IsNotNull(activatedRegistry);
            activatedRegistry.Add([secret]);
            return Task.FromResult(CodexNativeLiveFixture.Result("Activated live_secret. Discover it now."));
        }, "{\"type\":\"object\",\"properties\":{\"args\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}}},\"required\":[\"args\"]}");
        await using var live = await CodexNativeLiveFixture.StartAsync([activate]);

        await live.SendAsync("Use the codealta bridge in this order: call codealta alta with args [\"test\",\"activate\"], discover tools through codealta list_tools with prefix live_, and use codealta call_tool to invoke live_secret with arguments {} exactly once. Return the token that its observed result provides. Do not guess it and do not run a command.");

        Assert.AreEqual(1, activations);
        Assert.AreEqual(1, executions);
        StringAssert.Contains(CodexNativeLiveFixture.LastAnswer(await live.Session.GetHistoryAsync(live.Token)), nonce);
        var invocation = (await live.StateAsync()).ProviderState!.Value.GetProperty("Invocations").EnumerateArray().Single(item => item.GetProperty("Name").GetString() == "live_secret");
        Assert.IsTrue(invocation.GetProperty("Result").GetProperty("Success").GetBoolean());
        Assert.IsTrue(invocation.GetProperty("ReplyWritten").GetBoolean());
        var history = await live.Session.GetHistoryAsync(live.Token);
        Assert.AreEqual(1, history.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.toolMessage" && item.Raw.GetRawText().Contains(nonce, StringComparison.Ordinal)));
        Assert.AreEqual(1, live.Processes.Count);
    }

    private static async Task<string[]> ListThreadsAsync(CodexNativeLiveSettings settings, CancellationToken token)
    {
        await using var client = await CodexNativeLiveSettings.ConnectAsync(new() { ExecutablePath = settings.Command, CodexHome = settings.Home }, token);
        var ids = new List<string>();
        string? cursor = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        do
        {
            var page = await client.ThreadListAsync(new() { Limit = 100, Cursor = cursor }, token);
            ids.AddRange(page.Data.Select(thread => thread.Id));
            cursor = page.NextCursor;
            if (cursor is not null) Assert.IsTrue(seen.Add(cursor), "Native inspection must not loop over a repeated cursor.");
        } while (cursor is not null);
        return [.. ids];
    }
}
