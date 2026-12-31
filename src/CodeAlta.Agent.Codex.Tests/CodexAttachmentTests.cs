using CodeAlta.Agent.Runtime;

namespace CodeAlta.Agent.Codex.Tests;

[TestClass]
public sealed class CodexAttachmentTests
{
    [TestMethod]
    public async Task LegacySessionCleanup_PreservesAContextBackedAttachment()
    {
        await using var fixture = new CodexRecoveryFixture();
        await fixture.InitializeAsync(fixture.Binding(), fixture.UserHistory());
        var context = FreshContext(fixture);
        var attachment = fixture.Executor.AttachSession(context);
        var first = await CodexTurnExecutorTests.ExecuteAsync(fixture.Executor, CodexTurnExecutorTests.Request([CodexTurnExecutorTests.User("initial")]) with { State = context.State });

        await fixture.Executor.DisposeProviderSessionAsync("session");

        await fixture.Server.Client.AccountReadAsync(new());
        await CodexTurnExecutorTests.ExecuteAsync(fixture.Executor, CodexTurnExecutorTests.Request([CodexTurnExecutorTests.User("initial"), first.AssistantMessage, CodexTurnExecutorTests.User("continue")], first));
        Assert.AreEqual(1, fixture.Factory.Connections.Count);
        Assert.AreEqual(2, fixture.Server.Requests("turn/start").Length);
        await fixture.Executor.DetachSessionAsync(attachment);
        await Assert.ThrowsAsync<IOException>(() => fixture.Server.Client.AccountReadAsync(new()));
    }

    [TestMethod]
    public async Task StaleAttachmentToken_CannotCloseAReplacementOrRetainedDescendantOwner()
    {
        await using var fixture = new CodexRecoveryFixture();
        await fixture.InitializeAsync(fixture.Binding(), fixture.UserHistory());
        var context = FreshContext(fixture);
        var original = (CodexAttachment)fixture.Executor.AttachSession(context);
        await CodexTurnExecutorTests.ExecuteAsync(fixture.Executor, CodexTurnExecutorTests.Request([CodexTurnExecutorTests.User("original")]) with { State = context.State });
        using var child = original.Owner.Leases.Acquire(CodexOwnerLeases.Kind.Descendant);

        await fixture.Executor.DetachSessionAsync(original);
        var replacement = (CodexAttachment)fixture.Executor.AttachSession(context);
        await CodexTurnExecutorTests.ExecuteAsync(fixture.Executor, CodexTurnExecutorTests.Request([CodexTurnExecutorTests.User("replacement")]) with { State = context.State, RunId = new("replacement-run") });
        await fixture.Executor.DetachSessionAsync(original);
        await fixture.Executor.DisposeProviderSessionAsync("session");

        Assert.AreNotSame(original.Owner, replacement.Owner);
        Assert.AreNotEqual(original.Owner.OwnerId, replacement.Owner.OwnerId);
        Assert.AreEqual(2, fixture.Factory.Connections.Count);
        foreach (var server in fixture.Factory.Connections) await server.Client.AccountReadAsync(new());
        Assert.AreEqual(1, fixture.Factory.Connections[0].Requests("turn/start").Length);
        Assert.AreEqual(1, fixture.Factory.Connections[1].Requests("turn/start").Length);

        await fixture.Executor.ShutdownAsync().WithinAsync(TestTime.Seconds(5));

        foreach (var server in fixture.Factory.Connections) await Assert.ThrowsAsync<IOException>(() => server.Client.AccountReadAsync(new()));
        Assert.ThrowsExactly<ObjectDisposedException>(() => original.Owner.Leases.Acquire(CodexOwnerLeases.Kind.Descendant));
        Assert.ThrowsExactly<ObjectDisposedException>(() => replacement.Owner.Leases.Acquire(CodexOwnerLeases.Kind.Operation));
    }

    [TestMethod]
    public async Task RetiringParent_PreservesBackgroundProcessUntilExplicitOwnerShutdown()
    {
        await using var fixture = new CodexRecoveryFixture();
        await fixture.InitializeAsync(fixture.Binding(), fixture.UserHistory());
        fixture.Factory.Configure = server => server.BackgroundTerminals.Add(ScriptedCodexServer.Background("retained-process"));
        var context = FreshContext(fixture);
        var attachment = (CodexAttachment)fixture.Executor.AttachSession(context);
        await CodexTurnExecutorTests.ExecuteAsync(fixture.Executor, CodexTurnExecutorTests.Request([CodexTurnExecutorTests.User("run")]) with { State = context.State });
        Assert.IsTrue(attachment.Owner.Leases.HasRetainedWork);
        Assert.AreEqual("codex:thread-1:terminal:retained-process", fixture.Executor.GetBackgroundTasks("session").Single().TaskId);

        await fixture.Executor.DetachSessionAsync(attachment);

        await fixture.Server.Client.AccountReadAsync(new());
        Assert.IsTrue(attachment.Owner.Leases.HasRetainedWork);
        var journal = await fixture.Store.ReadEventsAsync("session");
        Assert.IsTrue(journal.OfType<AgentRawEvent>().Any(item => item.BackendEventType == "codex.ownerCheckpoint"));
        await fixture.Executor.ShutdownAsync().WithinAsync(TestTime.Seconds(5));
        await Assert.ThrowsAsync<IOException>(() => fixture.Server.Client.AccountReadAsync(new()));
        Assert.IsFalse(attachment.Owner.Leases.HasRetainedWork);
    }

    [TestMethod]
    public async Task RetiringAttachment_PreservesAnInFlightControlOperation()
    {
        await using var fixture = new CodexRecoveryFixture();
        await fixture.InitializeAsync(fixture.Binding(), fixture.UserHistory());
        fixture.Factory.Configure = server => server.BackgroundTerminals.Add(ScriptedCodexServer.Background("pending-process"));
        var context = FreshContext(fixture);
        var attachment = (CodexAttachment)fixture.Executor.AttachSession(context);
        await CodexTurnExecutorTests.ExecuteAsync(fixture.Executor, CodexTurnExecutorTests.Request([CodexTurnExecutorTests.User("run")]) with { State = context.State });
        var block = fixture.Server.BlockNextClientWrite("thread/backgroundTerminals/terminate");
        var stopping = fixture.Executor.StopBackgroundTaskAsync("session", "codex:thread-1:terminal:pending-process", CancellationToken.None);
        await block.Entered.Task.WithinAsync(TestTime.Seconds(5));

        await fixture.Executor.DetachSessionAsync(attachment);

        Assert.IsFalse(stopping.IsCompleted);
        Assert.IsFalse(attachment.Owner.Leases.TryRetire());
        block.Release.TrySetResult();
        Assert.IsTrue(await stopping.WithinAsync(TestTime.Seconds(5)));
        await fixture.Executor.DetachSessionAsync(attachment);
        await Assert.ThrowsAsync<IOException>(() => fixture.Server.Client.AccountReadAsync(new()));
    }

    [TestMethod]
    public async Task RetainedChild_InstructionChangesReachTheRootWithoutClosingItsProcess()
    {
        await using var fixture = new CodexRecoveryFixture();
        await fixture.InitializeAsync(fixture.Binding(), fixture.UserHistory());
        var context = FreshContext(fixture);
        var attachment = (CodexAttachment)fixture.Executor.AttachSession(context);
        var first = await CodexTurnExecutorTests.ExecuteAsync(fixture.Executor,
            CodexTurnExecutorTests.Request([CodexTurnExecutorTests.User("one")]) with { State = context.State, SessionInstructions = "initial" });
        using (attachment.Owner.Leases.Acquire(CodexOwnerLeases.Kind.Descendant))
        {
            var second = await CodexTurnExecutorTests.ExecuteAsync(fixture.Executor,
                CodexTurnExecutorTests.Request([CodexTurnExecutorTests.User("one"), first.AssistantMessage, CodexTurnExecutorTests.User("two")], first)
                    with { SessionInstructions = "updated" });
            Assert.AreEqual(first.ProviderSessionId, second.ProviderSessionId);
            Assert.AreEqual(1, fixture.Factory.Connections.Count);
            var update = fixture.Server.Requests("thread/inject_items").Single().GetProperty("params");
            StringAssert.Contains(update.GetProperty("items")[0].GetProperty("content")[0].GetProperty("text").GetString()!, "updated");
        }
        await fixture.Executor.DetachSessionAsync(attachment);
    }

    private static AgentProviderSessionContext FreshContext(CodexRecoveryFixture fixture)
        => fixture.Context with { State = fixture.Context.State with { ProviderSessionId = null, ProviderState = null } };
}
