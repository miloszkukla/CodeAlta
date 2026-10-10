namespace CodeAlta.Agent.Codex.Tests;

[TestClass]
public sealed class CodexOwnerLeaseTests
{
    [TestMethod]
    [DataRow((int)CodexOwnerLeases.Kind.Attachment)]
    [DataRow((int)CodexOwnerLeases.Kind.Descendant)]
    [DataRow((int)CodexOwnerLeases.Kind.Background)]
    [DataRow((int)CodexOwnerLeases.Kind.Operation)]
    public void LiveLease_PreventsRetirementAndReleasesExactlyOnce(int leaseKind)
    {
        var kind = (CodexOwnerLeases.Kind)leaseKind;
        var owner = new CodexOwnerLeases();
        var lease = owner.Acquire(kind);

        Assert.IsFalse(owner.TryRetire());
        Assert.AreEqual(kind is CodexOwnerLeases.Kind.Descendant or CodexOwnerLeases.Kind.Background, owner.HasRetainedWork);
        lease.Dispose();
        lease.Dispose();

        Assert.IsTrue(owner.TryRetire());
        Assert.IsFalse(owner.TryRetire());
        Assert.ThrowsExactly<ObjectDisposedException>(() => owner.Acquire(kind));
    }

    [TestMethod]
    public void ParentAttachmentRetirement_PreservesDescendantBackgroundAndOperationOwnership()
    {
        var owner = new CodexOwnerLeases();
        var attachment = owner.Acquire(CodexOwnerLeases.Kind.Attachment);
        var child = owner.Acquire(CodexOwnerLeases.Kind.Descendant);
        var background = owner.Acquire(CodexOwnerLeases.Kind.Background);
        var operation = owner.Acquire(CodexOwnerLeases.Kind.Operation);

        attachment.Dispose();

        Assert.IsTrue(owner.HasRetainedWork);
        Assert.IsFalse(owner.TryRetire());
        child.Dispose();
        Assert.IsTrue(owner.HasRetainedWork);
        background.Dispose();
        Assert.IsFalse(owner.HasRetainedWork);
        Assert.IsFalse(owner.TryRetire(), "An in-flight operation still owns this process.");
        operation.Dispose();
        Assert.IsTrue(owner.TryRetire());
    }

    [TestMethod]
    public void ExplicitShutdown_RejectsEveryNewLeaseWithoutResurrection()
    {
        var owner = new CodexOwnerLeases();
        var child = owner.Acquire(CodexOwnerLeases.Kind.Descendant);

        owner.Shutdown();

        foreach (var kind in Enum.GetValues<CodexOwnerLeases.Kind>()) Assert.ThrowsExactly<ObjectDisposedException>(() => owner.Acquire(kind));
        child.Dispose();
        Assert.IsFalse(owner.HasRetainedWork);
        Assert.IsFalse(owner.TryRetire());
    }

    [TestMethod]
    public async Task ConcurrentRetireAndAcquire_AlwaysChooseOneOwnerTransition()
    {
        for (var iteration = 0; iteration < 64; iteration++)
        {
            var owner = new CodexOwnerLeases();
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var retirement = Task.Run(async () => { await start.Task; return owner.TryRetire(); });
            var acquisition = Task.Run(async () =>
            {
                await start.Task;
                try { return owner.Acquire(CodexOwnerLeases.Kind.Operation); }
                catch (ObjectDisposedException) { return null; }
            });

            start.SetResult();
            var retired = await retirement;
            var lease = await acquisition;

            Assert.AreEqual(retired, lease is null, "Retirement and acquisition cannot both win.");
            if (lease is not null) { lease.Dispose(); Assert.IsTrue(owner.TryRetire()); }
            Assert.ThrowsExactly<ObjectDisposedException>(() => owner.Acquire(CodexOwnerLeases.Kind.Attachment));
        }
    }
}
