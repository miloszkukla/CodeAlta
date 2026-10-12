using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Agent.Runtime;
using CodeAlta.Orchestration;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Agent.Codex.Tests;

[TestClass]
public sealed class CodexAgentHubRetirementTests
{
    [TestMethod]
    public async Task ReleasedHubHandle_PreservesOriginalNativeProcessAndLateJournalOutcome()
    {
        await using var fixture = new CodexAgentHubFixture();
        var handle = await fixture.StartBackgroundSessionAsync();
        var original = fixture.Server;

        await fixture.Hub.StopSessionAsync(handle.HandleId).WaitAsync(TimeSpan.FromSeconds(3));

        await original.Client.AccountReadAsync(new());
        using (var retirement = fixture.Protection.TryReserveRetirement(handle.SessionId))
            Assert.IsNull(retirement, "Retired attachment still owns native work that writes the root journal.");
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => fixture.Hub.RunAsync(handle.HandleId, new() { Input = AgentInput.Text("retired handle") }));
        await original.NotifyAsync("item/commandExecution/outputDelta", new JsonObject { ["threadId"] = "thread-1", ["turnId"] = "turn-1", ["itemId"] = "background-origin", ["delta"] = "retired hub output" });
        var final = ScriptedCodexServer.Command("background-origin", "completed", "retired hub final outcome");
        final["processId"] = "retained-process";
        await original.ItemAsync("item/completed", "turn-1", final);
        original.BackgroundTerminals.Clear();
        var history = await fixture.WaitForFinalAsync();

        Assert.AreEqual(1, history.OfType<AgentContentDeltaEvent>().Count(item => item.ContentId == "codex:thread-1:turn-1:background-origin:background:output" && item.Delta == "retired hub output"));
        var outcome = history.OfType<AgentContentCompletedEvent>().Single(item => item.ContentId == "codex:thread-1:turn-1:background-origin:background:completed");
        Assert.AreEqual("background-origin", outcome.Details!.Value.GetProperty("id").GetString());
        Assert.AreEqual("completed", outcome.Details.Value.GetProperty("status").GetString());
        Assert.AreEqual(1, history.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.toolMessage"));
        Assert.AreEqual(0, fixture.HostExecutions);
        Assert.AreEqual(1, original.Requests("turn/start").Length);
        Assert.AreEqual(0, original.Requests("turn/steer").Length);
        Assert.AreEqual(0, original.Requests("thread/inject_items").Length);
        Assert.AreEqual(1, fixture.Factory.Connections.Count);
        await fixture.Hub.DisposeAsync();
        using var finished = fixture.Protection.TryReserveRetirement(handle.SessionId);
        Assert.IsNotNull(finished, "Physical cleanup releases the original journal claim.");
    }

    [TestMethod]
    public async Task ExplicitHubShutdown_CancelsAndJoinsAllRetiredNativeRuntimes()
    {
        await using var fixture = new CodexAgentHubFixture();
        var handle = await fixture.StartBackgroundSessionAsync();
        var original = fixture.Server;
        await fixture.Hub.StopSessionAsync(handle.HandleId).WaitAsync(TimeSpan.FromSeconds(3));
        await original.Client.AccountReadAsync(new());
        var secondHandle = await fixture.StartBackgroundSessionAsync("hub-second");
        var second = fixture.Server;
        await fixture.Hub.StopSessionAsync(secondHandle.HandleId).WaitAsync(TimeSpan.FromSeconds(3));
        await second.Client.AccountReadAsync(new());

        await fixture.Hub.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.ThrowsAsync<IOException>(() => original.Client.AccountReadAsync(new()));
        await Assert.ThrowsAsync<IOException>(() => second.Client.AccountReadAsync(new()));
        Assert.AreEqual(0, fixture.HostExecutions);
        Assert.AreEqual(1, original.Requests("turn/start").Length);
        Assert.AreEqual(1, second.Requests("turn/start").Length);
        Assert.AreEqual(0, original.Requests("thread/inject_items").Length);
        Assert.AreEqual(0, second.Requests("thread/inject_items").Length);
        Assert.AreEqual(2, fixture.Factory.Connections.Count);
    }

    [TestMethod]
    public async Task FailedHubShutdown_RetainsTheOriginalUncooperativeNativeDependency()
    {
        await using var fixture = new CodexAgentHubFixture();
        var handle = await fixture.StartBackgroundSessionAsync();
        var original = fixture.Server;
        await fixture.Hub.StopSessionAsync(handle.HandleId).WaitAsync(TimeSpan.FromSeconds(3));
        await original.Client.AccountReadAsync(new());
        var block = original.BlockNextClientWrite("thread/backgroundTerminals/list", ignoreCancellation: true);
        await block.Entered.Task.WaitAsync(TimeSpan.FromSeconds(4));
        fixture.ExpectedShutdownFailure = true;
        AgentDependencyRetentionException retained;

        try { retained = await Assert.ThrowsAsync<AgentDependencyRetentionException>(() => fixture.Hub.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5))); }
        finally { block.Release.TrySetResult(); }

        Assert.IsTrue(AgentDependencyRetentionException.Contains(retained));
        Assert.IsNotNull(retained.Dependencies);
        Assert.IsTrue(ExceptionGraph(retained).OfType<AgentDependencyRetentionException>().Any(error => error.Dependencies is CodexSession), "The failure must retain the actual original native owner.");
        using (var retirement = fixture.Protection.TryReserveRetirement(handle.SessionId))
            Assert.IsNull(retirement, "Uncertain cleanup must retain the original journal protection.");
        await fixture.Provider.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<IOException>(() => original.Client.AccountReadAsync(new()));
        Assert.AreEqual(0, fixture.HostExecutions);
        Assert.AreEqual(1, original.Requests("turn/start").Length);
        Assert.AreEqual(1, fixture.Factory.Connections.Count);
    }

    private static IEnumerable<Exception> ExceptionGraph(Exception failure)
    {
        yield return failure;
        var children = failure is AggregateException aggregate ? aggregate.InnerExceptions : failure.InnerException is { } inner ? [inner] : [];
        foreach (var child in children)
            foreach (var nested in ExceptionGraph(child)) yield return nested;
    }
}

internal sealed class CodexAgentHubFixture : IAsyncDisposable
{
    private readonly List<CodexModelProviderRuntime> _providers = [];
    private FileSystemAgentSessionStore? _store;
    internal string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "codealta-codex-hub-" + Guid.NewGuid().ToString("N"));
    internal ScriptedCodexFactory Factory { get; } = new();
    internal CodexModelProviderRuntime Provider { get; }
    internal ModelProviderRegistry Registry { get; } = new();
    internal AgentHub Hub { get; }
    internal SessionRetentionProtection Protection { get; } = new();
    internal FileSystemAgentSessionStore Store => _store ?? throw new InvalidOperationException("No native attachment has supplied its journal yet.");
    internal ScriptedCodexServer Server => Factory.Connections.Last();
    internal int HostExecutions { get; private set; }
    internal int ProviderRuntimeCount => _providers.Count;
    internal bool ExpectedShutdownFailure { get; set; }

    internal CodexAgentHubFixture()
    {
        Directory.CreateDirectory(Path);
        Provider = new(Factory.CreateOptions(controlTimeout: TimeSpan.FromMilliseconds(200)));
        Registry.RegisterOrReplace(Provider.Descriptor, () =>
        {
            var runtime = _providers.Count == 0 ? Provider : new(Factory.CreateOptions(controlTimeout: TimeSpan.FromMilliseconds(200)));
            _providers.Add(runtime);
            return runtime;
        });
        Protection.SealParticipants(["fixture"]);
        Assert.IsTrue(Protection.Publish("fixture", [], true));
        Hub = new(Registry, Path, null, Protection);
        Factory.Configure = server => server.OnTurn = async (fake, _, turn) =>
        {
            var command = ScriptedCodexServer.Command("background-origin", "inProgress");
            command["processId"] = "retained-process";
            await fake.ItemAsync("item/started", turn, command);
            fake.BackgroundTerminals.Add(ScriptedCodexServer.Background("retained-process", "background-origin"));
            await fake.TextTurnAsync(turn, "background command remains running");
        };
    }
    internal async Task<AgentSessionHandle> StartBackgroundSessionAsync(string sessionId = "hub-session", AgentPermissionRequestHandler? permission = null, AgentNativeChildHost? nativeChildren = null)
    {
        var handle = await Hub.StartSessionAsync(new()
        {
            SessionId = sessionId, ProviderKey = "codex-server", Model = "test-model", WorkingDirectory = Path,
            OnPermissionRequest = permission ?? (static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce))),
            NativeChildren = nativeChildren,
            Tools = [CodexBridgeTests.Tool("codex_native", (_, _) => { HostExecutions++; return Task.FromResult(CodexBridgeTests.Result("must not execute")); })],
        });
        _store ??= (FileSystemAgentSessionStore)((CodexTurnExecutor)_providers[^1].CreateTurnExecutor()).GetJournalStore(handle.SessionId);
        await Hub.RunAsync(handle.HandleId, new() { Input = AgentInput.Text("start owned background command") }).WaitAsync(TimeSpan.FromSeconds(3));
        return handle;
    }
    internal async Task<IReadOnlyList<AgentEvent>> WaitForFinalAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var history = await Store.ReadEventsAsync("hub-session", deadline.Token);
            if (history.OfType<AgentContentCompletedEvent>().Any(item => item.ContentId == "codex:thread-1:turn-1:background-origin:background:completed")) return history;
            await Task.Delay(1, deadline.Token);
        }
    }
    public async ValueTask DisposeAsync()
    {
        try { await Hub.DisposeAsync(); }
        catch (Exception error) when (ExpectedShutdownFailure && AgentDependencyRetentionException.Contains(error)) { }
        foreach (var provider in _providers.Count == 0 ? [Provider] : _providers)
        {
            await provider.StopAsync();
            await provider.DisposeAsync();
        }
        await Registry.DisposeAsync();
        await Factory.DisposeAsync();
        if (Directory.Exists(Path)) Directory.Delete(Path, true);
    }
}
