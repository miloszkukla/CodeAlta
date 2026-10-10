using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Agent.Runtime;

namespace CodeAlta.Agent.Codex.Tests;

[TestClass]
public sealed class CodexPhase3AcknowledgementAndPollingTests
{
    [TestMethod]
    public async Task AcceptedSecondTurnWithoutAcknowledgement_ColdRecoverySendsOnlyTheThirdInput()
    {
        await using var fixture = new CodexReviewCoreFixture();
        await fixture.CreateAsync();
        await fixture.Session.SendAsync(new() { Input = AgentInput.Text("first input") }).WaitAsync(TimeSpan.FromSeconds(5));
        var firstClientId = fixture.Server.Requests("turn/start").Single().GetProperty("params").GetProperty("clientUserMessageId").GetString()!;
        string? acceptedClientId = null;
        fixture.Server.OnRequest = (fake, frame) =>
        {
            if (frame.GetProperty("method").GetString() != "turn/start") return Task.FromResult(false);
            acceptedClientId = frame.GetProperty("params").GetProperty("clientUserMessageId").GetString();
            fake.Disconnect();
            return Task.FromResult(true);
        };

        await Assert.ThrowsAsync<IOException>(() => fixture.Session.SendAsync(new() { Input = AgentInput.Text("second accepted input") }).WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.IsNotNull(acceptedClientId);
        var state = (await fixture.Store.GetStateAsync("session"))!;
        Assert.IsTrue(state.ProviderState!.Value.GetProperty("BootstrapAcknowledged").GetBoolean());
        Assert.IsTrue(state.ProviderState.Value.GetProperty("InputPending").GetBoolean());
        Assert.AreEqual(1, state.ProviderState.Value.GetProperty("PendingUsers").GetInt32());
        var history = await fixture.Store.ReadEventsAsync("session");
        await fixture.Session.DisposeAsync();
        await fixture.Executor.DisposeAsync();
        fixture.Factory.Configure = server =>
        {
            server.PageSize = 1;
            server.NativeTurns.Add(ScriptedCodexServer.Turn("turn-1", "completed"));
            server.NativeTurns.Add(ScriptedCodexServer.Turn("turn-2", "completed"));
            server.NativeItems.Add(ScriptedCodexServer.ItemEntry("turn-1", ScriptedCodexServer.UserMessage("first-native", firstClientId, "first input")));
            server.NativeItems.Add(ScriptedCodexServer.ItemEntry("turn-2", ScriptedCodexServer.UserMessage("second-native", acceptedClientId, "second accepted input")));
            server.OnRequest = async (fake, frame) =>
            {
                if (frame.GetProperty("method").GetString() != "turn/start") return false;
                await fake.ReplyAsync(frame, new JsonObject { ["turn"] = ScriptedCodexServer.Turn("turn-3", "inProgress") });
                await fake.TextTurnAsync("turn-3", "third native answer");
                return true;
            };
        };
        await using var fresh = new CodexTurnExecutor(fixture.Factory.CreateOptions());
        var recovered = await fresh.RecoverAsync(fixture.Context with { State = state, History = history }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        var recoveredUsers = recovered.State.ProviderState!.Value.GetProperty("Users").GetInt32();
        await using var session = new AgentSession(new("codex-server"), fixture.Context.Provider, fixture.Context.Summary, recovered.State, recovered.History, fixture.Store, fresh, fixture.Context.Options);

        await session.SendAsync(new() { Input = AgentInput.Text("third input") }).WaitAsync(TimeSpan.FromSeconds(5));

        var input = fixture.Server.Requests("turn/start").Single().GetProperty("params").GetProperty("input");
        Assert.AreEqual(1, input.GetArrayLength(), "Cold recovery must count the already accepted second input even after bootstrap completed.");
        Assert.AreEqual("third input", input[0].GetProperty("text").GetString());
        Assert.AreEqual(2, recoveredUsers);
        Assert.IsFalse(recovered.State.ProviderState.Value.GetProperty("InputPending").GetBoolean());
        Assert.AreEqual(0, recovered.State.ProviderState.Value.GetProperty("PendingUsers").GetInt32());
        Assert.AreEqual(2, fixture.Factory.Connections.Count);
        Assert.AreEqual(1, fixture.Server.Requests("thread/resume").Length);
        Assert.AreEqual(0, fixture.Server.Requests("thread/inject_items").Length);
        Assert.AreEqual(3, (await session.GetHistoryAsync()).OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.userMessage"));
    }

    [TestMethod]
    public async Task TimedOutBackgroundPoll_RetriesAndRetiresTheDetachedOwner()
    {
        await using var fixture = new CodexBackgroundPollFixture();
        await fixture.StartAsync();
        var timedOut = await fixture.TimeoutOnePollAsync();
        fixture.Server.BackgroundTerminals.Clear();
        await fixture.Executor.DetachSessionAsync(fixture.Attachment);

        await fixture.PollRetried.Task.WaitAsync(TimeSpan.FromSeconds(4));
        await fixture.Attachment.Owner.Retirement.WaitAsync(TimeSpan.FromSeconds(4));

        Assert.IsTrue(timedOut);
        Assert.IsTrue(fixture.PollAttempts >= 2);
        Assert.AreEqual(0, fixture.Attachment.Owner.BackgroundTasks.Count);
        await Assert.ThrowsAsync<IOException>(() => fixture.Server.Client.AccountReadAsync(new()));
        Assert.AreEqual(1, fixture.Server.Requests("turn/start").Length);
        Assert.AreEqual(1, fixture.Factory.Connections.Count);
    }

    [TestMethod]
    public async Task CompletedPollingTimeout_DoesNotBecomePermanentShutdownDependencyRetention()
    {
        await using var fixture = new CodexBackgroundPollFixture();
        await fixture.StartAsync();
        Assert.IsTrue(await fixture.TimeoutOnePollAsync());
        await fixture.Server.Client.AccountReadAsync(new());
        Exception? failure = null;

        try { await fixture.Executor.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(3)); }
        catch (Exception error) { failure = error; }

        Assert.IsNull(failure, "A completed polling task's TimeoutException is a worker outcome, not an unjoined shutdown deadline: " + failure);
        await fixture.Executor.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAsync<IOException>(() => fixture.Server.Client.AccountReadAsync(new()));
        Assert.IsTrue(fixture.Attachment.Owner.Retirement.IsCompletedSuccessfully);
        Assert.AreEqual(1, fixture.Server.Requests("turn/start").Length);
    }

    [TestMethod]
    public async Task UnjoinedPollingWriter_ReportsOwnedDeadlineAndJoinsAfterRelease()
    {
        await using var fixture = new CodexBackgroundPollFixture();
        await fixture.StartAsync();
        var block = fixture.Server.BlockNextClientWrite("thread/backgroundTerminals/list", ignoreCancellation: true);
        await block.Entered.Task.WaitAsync(TimeSpan.FromSeconds(4));
        AgentDependencyRetentionException retained;

        try { retained = await Assert.ThrowsAsync<AgentDependencyRetentionException>(() => fixture.Executor.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(3))); }
        finally { block.Release.TrySetResult(); }

        Assert.AreEqual("owner shutdown", retained.Stage);
        Assert.IsInstanceOfType<CodexTurnExecutor>(retained.Dependencies);
        var owner = retained.InnerExceptions.OfType<AgentDependencyRetentionException>().Single();
        Assert.AreEqual("native terminal shutdown", owner.Stage);
        Assert.AreSame(fixture.Attachment.Owner, owner.Dependencies);
        Assert.IsInstanceOfType<TimeoutException>(owner.InnerExceptions.Single());
        await fixture.Executor.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAsync<IOException>(() => fixture.Server.Client.AccountReadAsync(new()));
        Assert.IsTrue(fixture.Attachment.Owner.Retirement.IsCompletedSuccessfully);
        Assert.AreEqual(1, fixture.Server.Requests("turn/start").Length);
    }
}

internal sealed class CodexBackgroundPollFixture : IAsyncDisposable
{
    private readonly string _path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "codealta-codex-poll-" + Guid.NewGuid().ToString("N"));
    internal ScriptedCodexFactory Factory { get; } = new();
    internal CodexTurnExecutor Executor { get; }
    internal CodexAttachment Attachment { get; private set; } = null!;
    internal ScriptedCodexServer Server => Factory.Connections.Single();
    internal TaskCompletionSource PollRetried { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal int PollAttempts { get; private set; }
    private bool _mayHaveCompletedTimeout;

    internal CodexBackgroundPollFixture() => Executor = new(Factory.CreateOptions(controlTimeout: TimeSpan.FromMilliseconds(250)));
    internal async Task StartAsync()
    {
        Directory.CreateDirectory(_path);
        var store = new FileSystemAgentSessionStore(new(_path));
        var provider = CodexTurnExecutorTests.Request([]).Provider;
        var summary = new AgentSessionSummary { SessionId = "session", ProviderId = new("codex-server"), ProtocolFamily = provider.ProtocolFamily, ProviderKey = provider.ProviderKey, WorkingDirectory = _path, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
        var state = new AgentSessionState { SessionId = "session", ProtocolFamily = provider.ProtocolFamily, ProviderKey = provider.ProviderKey, UpdatedAt = DateTimeOffset.UtcNow };
        await store.UpsertSessionAsync(summary);
        await store.UpsertStateAsync(state);
        Factory.Configure = server => server.BackgroundTerminals.Add(ScriptedCodexServer.Background("poll-owned-process"));
        Attachment = (CodexAttachment)Executor.AttachSession(new(new("codex-server"), provider, summary, state, [], store, new() { WorkingDirectory = _path,
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)) }));
        await CodexTurnExecutorTests.ExecuteAsync(Executor, CodexTurnExecutorTests.Request([CodexTurnExecutorTests.User("start background")]) with { State = state, WorkingDirectory = _path });
        Assert.AreEqual("codex:thread-1:terminal:poll-owned-process", Attachment.Owner.BackgroundTasks.Single().TaskId);
    }
    internal async Task<bool> TimeoutOnePollAsync()
    {
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Server.OnRequest = (_, frame) =>
        {
            if (frame.GetProperty("method").GetString() != "thread/backgroundTerminals/list") return Task.FromResult(false);
            PollAttempts++;
            if (PollAttempts == 1) { requested.TrySetResult(); return Task.FromResult(true); }
            PollRetried.TrySetResult();
            return Task.FromResult(false);
        };
        await requested.Task.WaitAsync(TimeSpan.FromSeconds(4));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (Server.Client.PendingCount != 0) await Task.Delay(1, deadline.Token);
        _mayHaveCompletedTimeout = true;
        await Server.Client.AccountReadAsync(new());
        return PollAttempts == 1;
    }
    public async ValueTask DisposeAsync()
    {
        try { await Executor.DisposeAsync(); }
        catch (AgentDependencyRetentionException) when (_mayHaveCompletedTimeout) { }
        finally
        {
            await Factory.DisposeAsync();
            if (Directory.Exists(_path)) Directory.Delete(_path, true);
        }
    }
}
