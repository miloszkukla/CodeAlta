using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Agent.Runtime;

namespace CodeAlta.Agent.Codex.Tests;

[TestClass]
public sealed class CodexRecoveryFailureTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RecoveryPersistenceFailure_PreventsNativeInjection(bool atInjectionIntent)
    {
        await using var fixture = new CodexRecoveryFixture();
        await fixture.InitializeAsync(fixture.Binding(fixture.Invocation(CodexBridgeTests.Result("observed"))), fixture.PendingHistory());
        fixture.Factory.Configure = server => fixture.History(server, fixture.Dynamic("inProgress"));
        var failing = new FaultingCodexJournalStore(fixture.Store)
        {
            FailAppend = events => atInjectionIntent ? Attempted(events) : events.OfType<AgentRawEvent>().Any(item => item.BackendEventType == "local.toolMessage"),
        };
        fixture.Context = fixture.Context with { Store = failing };

        var error = await Assert.ThrowsExactlyAsync<IOException>(() => fixture.RecoverAsync());

        Assert.AreEqual("Scripted recovery persistence failed.", error.Message);
        Assert.AreEqual(0, fixture.Server.Requests("thread/inject_items").Length);
        Assert.AreEqual(0, fixture.Server.Requests("turn/start").Length);
        var history = await fixture.Store.ReadEventsAsync("session");
        Assert.AreEqual(atInjectionIntent ? 1 : 0, history.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.toolMessage"));
        Assert.IsFalse(Attempted(history));
    }

    [TestMethod]
    public async Task LostPostInjectionCheckpoint_FreshProcessUsesCommittedIntentAndNativeProof()
    {
        await using var fixture = new CodexRecoveryFixture();
        await fixture.InitializeAsync(fixture.Binding(fixture.Invocation(CodexBridgeTests.Result("observed"))), fixture.PendingHistory());
        JsonElement? injected = null;
        fixture.Factory.Configure = server =>
        {
            fixture.History(server, fixture.Dynamic("inProgress"));
            server.OnRequest = (_, frame) =>
            {
                if (frame.GetProperty("method").GetString() == "thread/inject_items") injected = frame.GetProperty("params").GetProperty("items")[0].Clone();
                return Task.FromResult(false);
            };
        };
        fixture.Context = fixture.Context with { Store = new FaultingCodexJournalStore(fixture.Store)
        {
            FailAppend = events => events.OfType<AgentRawEvent>().Where(item => item.BackendEventType == "codex.ownerCheckpoint")
                .Any(item => item.Raw.GetProperty("Binding").GetProperty("Invocations")[0].GetProperty("RecoveryDelivered").GetBoolean()),
        } };

        await Assert.ThrowsExactlyAsync<IOException>(() => fixture.RecoverAsync());

        Assert.IsNotNull(injected);
        var context = fixture.Context with { Store = fixture.Store, History = await fixture.Store.ReadEventsAsync("session") };
        fixture.Factory.Configure = server =>
        {
            fixture.History(server, fixture.Dynamic("inProgress"));
            server.NativeItems.Add(ScriptedCodexServer.ItemEntry("turn-1", new JsonObject
            {
                ["type"] = "functionCallOutput", ["id"] = injected.Value.GetProperty("id").GetString(), ["name"] = injected.Value.GetProperty("name").GetString(),
                ["namespace"] = injected.Value.GetProperty("namespace").GetString(), ["output"] = JsonNode.Parse(injected.Value.GetProperty("output").GetRawText()),
            }));
        };
        await using var fresh = new CodexTurnExecutor(fixture.Factory.CreateOptions());

        var recovered = await fresh.RecoverAsync(context, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.IsTrue(fixture.ReadBinding(recovered.State).Invocations.Single().RecoveryDelivered);
        Assert.IsNull(fixture.ReadBinding(recovered.State).RecoveryBlockedReason);
        Assert.AreEqual(1, fixture.Factory.Connections.Sum(server => server.Requests("thread/inject_items").Length));
        Assert.AreEqual(0, fixture.Factory.Connections.Sum(server => server.Requests("turn/start").Length));
        Assert.AreEqual(1, recovered.History.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.toolMessage"));
    }

    [TestMethod]
    [DataRow("root")]
    [DataRow("provider")]
    [DataRow("command")]
    [DataRow("home")]
    public async Task DurableOwnerCheckpoint_RejectsForeignProfileBeforeNativeResume(string mismatch)
    {
        await using var fixture = new CodexRecoveryFixture();
        await fixture.InitializeAsync(fixture.Binding(), fixture.UserHistory());
        var checkpoint = new CodexOwnerCheckpoint
        {
            OwnerId = fixture.ReadBinding(fixture.Context.State).OwnerId, RootSessionId = mismatch == "root" ? "foreign" : "session", ProviderKey = mismatch == "provider" ? "foreign" : "codex-server",
            Sequence = 1, Binding = fixture.ReadBinding(fixture.Context.State), WorkingDirectory = fixture.Path,
            Command = mismatch == "command" ? "foreign-command" : Environment.ProcessPath, CodexHome = mismatch == "home" ? "/foreign-home" : null,
        };
        var raw = new AgentRawEvent(new("codex-server"), "session", DateTimeOffset.UtcNow, "codex.ownerCheckpoint", JsonSerializer.SerializeToElement(checkpoint, CodexRuntimeJsonContext.Default.CodexOwnerCheckpoint));
        fixture.Context = fixture.Context with { History = [.. fixture.Context.History, raw] };

        var error = await Assert.ThrowsExactlyAsync<IOException>(() => fixture.RecoverAsync());

        StringAssert.Contains(error.Message, "owner does not match");
        Assert.AreEqual(0, fixture.Factory.Connections.Count);
    }

    private static bool Attempted(IReadOnlyList<AgentEvent> events) => events.OfType<AgentRawEvent>().Where(item => item.BackendEventType == "codex.ownerCheckpoint")
        .Any(item => item.Raw.GetProperty("Binding").GetProperty("Invocations").EnumerateArray().Any(invocation => invocation.GetProperty("RecoveryAttempted").GetBoolean()));
}

internal sealed class FaultingCodexJournalStore(IAgentSessionJournalStore inner) : IAgentSessionJournalStore
{
    internal Func<IReadOnlyList<AgentEvent>, bool>? FailAppend { get; init; }
    internal Func<IReadOnlyList<AgentEvent>, Task>? BeforeAppend { get; init; }
    internal Func<AgentSessionState, Task>? BeforeState { get; init; }
    public async Task AppendEventsAsync(string protocolFamily, string providerKey, string sessionId, IReadOnlyList<AgentEvent> events, CancellationToken cancellationToken = default)
    {
        if (BeforeAppend is { } before) await before(events);
        if (FailAppend?.Invoke(events) == true) throw new IOException("Scripted recovery persistence failed.");
        await inner.AppendEventsAsync(protocolFamily, providerKey, sessionId, events, cancellationToken);
    }
    public Task UpsertSessionAsync(AgentSessionSummary session, CancellationToken cancellationToken = default) => inner.UpsertSessionAsync(session, cancellationToken);
    public Task<AgentSessionSummary?> GetSessionAsync(string protocolFamily, string providerKey, string sessionId, CancellationToken cancellationToken = default) => inner.GetSessionAsync(protocolFamily, providerKey, sessionId, cancellationToken);
    public Task<AgentSessionSummary?> GetSessionSummaryAsync(string sessionId, CancellationToken cancellationToken = default) => inner.GetSessionSummaryAsync(sessionId, cancellationToken);
    public IAsyncEnumerable<AgentSessionSummary> ListSessionSummariesAsync(string protocolFamily, string providerKey, CancellationToken cancellationToken = default) => inner.ListSessionSummariesAsync(protocolFamily, providerKey, cancellationToken);
    public IAsyncEnumerable<AgentSessionSummary> ListSessionSummariesAsync(CancellationToken cancellationToken = default) => inner.ListSessionSummariesAsync(cancellationToken);
    public Task<IReadOnlyList<AgentEvent>> ReadEventsAsync(string protocolFamily, string providerKey, string sessionId, CancellationToken cancellationToken = default) => inner.ReadEventsAsync(protocolFamily, providerKey, sessionId, cancellationToken);
    public async Task UpsertStateAsync(AgentSessionState state, CancellationToken cancellationToken = default)
    {
        if (BeforeState is { } before) await before(state);
        await inner.UpsertStateAsync(state, cancellationToken);
    }
    public Task<AgentSessionState?> GetStateAsync(string protocolFamily, string providerKey, string sessionId, CancellationToken cancellationToken = default) => inner.GetStateAsync(protocolFamily, providerKey, sessionId, cancellationToken);
    public Task<AgentSessionState?> GetStateAsync(string sessionId, CancellationToken cancellationToken = default) => inner.GetStateAsync(sessionId, cancellationToken);
    public Task<bool> DeleteSessionAsync(string protocolFamily, string providerKey, string sessionId, CancellationToken cancellationToken = default) => inner.DeleteSessionAsync(protocolFamily, providerKey, sessionId, cancellationToken);
    public IAsyncEnumerable<AgentSessionMetadata> ListSessionsAsync(AgentSessionListFilter? filter = null, CancellationToken cancellationToken = default) => inner.ListSessionsAsync(filter, cancellationToken);
    public Task<AgentSessionMetadata?> GetSessionAsync(string sessionId, CancellationToken cancellationToken = default) => inner.GetSessionAsync(sessionId, cancellationToken);
    public Task<IReadOnlyList<AgentEvent>> ReadEventsAsync(string sessionId, CancellationToken cancellationToken = default) => inner.ReadEventsAsync(sessionId, cancellationToken);
    public Task<bool> DeleteSessionAsync(string sessionId, CancellationToken cancellationToken = default) => inner.DeleteSessionAsync(sessionId, cancellationToken);
}
