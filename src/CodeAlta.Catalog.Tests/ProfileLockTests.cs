using CodeAlta.Core.IO;
using CodeAlta.Core.Storage;

namespace CodeAlta.Catalog.Tests;

[TestClass]
public sealed class ProfileLockTests
{
    [TestMethod]
    public void InstanceLockExcludesAnotherMachineButLeavesItsDeveloperInstanceIndependent()
    {
        using var left = new TempFolder();
        using var right = new TempFolder();
        var documents = new InMemoryProfileDocuments();
        using var first = ProfileDocuments.Register(left.Path, documents);
        using var second = ProfileDocuments.Register(right.Path, new Peer(right.Path, left.Path, documents));

        using (var running = ProfileLock.AcquireInstance(left.Path))
        {
            Assert.IsNotNull(running);
            Assert.ThrowsExactly<ProfileInUseException>(() => ProfileLock.AcquireInstance(right.Path));
            using var developer = ProfileLock.AcquireInstance(Path.Combine(right.Path, "dev"));
            Assert.IsNotNull(developer);
        }

        Assert.IsEmpty(documents.List(left.Path));
        using var next = ProfileLock.AcquireInstance(right.Path);
        Assert.IsNotNull(next);
        Assert.IsEmpty(Directory.GetFileSystemEntries(left.Path));
        Assert.IsEmpty(Directory.GetFileSystemEntries(right.Path));
    }

    [TestMethod]
    public async Task ConfigReentrancyHoldsTheSharedLockUntilTheLastRelease()
    {
        using var left = new TempFolder();
        using var right = new TempFolder();
        var documents = new InMemoryProfileDocuments();
        using var first = ProfileDocuments.Register(left.Path, documents);
        using var second = ProfileDocuments.Register(right.Path, new Peer(right.Path, left.Path, documents));
        var config = Path.Combine(left.Path, "config.toml");
        var peerLock = Path.Combine(right.Path, "config.toml.lock");
        using (var outer = ConfigFileLock.Acquire(config))
        {
            using var inner = ConfigFileLock.Acquire(config);
            outer.Dispose();
            Assert.ThrowsExactly<TimeoutException>(() => ProfileLock.Acquire(peerLock, TimeSpan.Zero));
        }

        await using (var held = await ProfileLock.AcquireAsync(peerLock, TimeSpan.Zero))
        {
            using var stop = new CancellationTokenSource();
            stop.Cancel();
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => ProfileLock.AcquireAsync(config + ".lock", stop.Token).AsTask());
        }

        Assert.IsEmpty(documents.List(left.Path));
        Assert.IsEmpty(Directory.GetFileSystemEntries(left.Path));
        Assert.IsEmpty(Directory.GetFileSystemEntries(right.Path));
    }

    [TestMethod]
    public void SessionHolderIsVisibleToTheOtherClientAndStaleReleaseCannotRemoveANewOwner()
    {
        using var left = new TempFolder();
        using var right = new TempFolder();
        var documents = new InMemoryProfileDocuments();
        using var first = ProfileDocuments.Register(left.Path, documents);
        using var second = ProfileDocuments.Register(right.Path, new Peer(right.Path, left.Path, documents));
        var writer = new SessionLeaseStore(new CatalogOptions { GlobalRoot = left.Path });
        var reader = new SessionLeaseStore(new CatalogOptions { GlobalRoot = right.Path });
        var owner = new SessionLeaseOwner(SessionLeaseOwner.NodeKind, "one");
        using var held = writer.TryAcquire("Test-Session", owner);
        Assert.IsNotNull(held);
        Assert.AreEqual(held.Holder, reader.TryReadHolder("Test-Session"));
        Assert.AreEqual(held.Holder, reader.ListHeld().Single());
        Assert.IsNull(reader.TryAcquire("test-session", owner));
        Assert.IsFalse(Directory.Exists(writer.LeasesDirectory));
        Assert.IsFalse(Directory.Exists(reader.LeasesDirectory));

        // Simulate an operator removing a stale document, then a late release from the old host.
        var old = documents.Get(held.Path)!;
        documents.Commit([new(old.Path, null, old.Version)]);
        using var successor = reader.TryAcquire("Test-Session", new SessionLeaseOwner(SessionLeaseOwner.CliKind, "two"));
        Assert.IsNotNull(successor);
        held.Dispose();
        Assert.AreEqual(successor.Holder, writer.TryReadHolder("Test-Session"));
        successor.Dispose();
        Assert.IsNull(writer.TryReadHolder("Test-Session"));
        Assert.IsEmpty(documents.List(left.Path));
    }

    [TestMethod]
    public void FailedReleaseAllowsRecoveryWithLocalProofAndMissingProofBlocksTakeover()
    {
        using var left = new TempFolder();
        using var right = new TempFolder();
        var documents = new InMemoryProfileDocuments();
        var peer = new Peer(right.Path, left.Path, documents);
        using var first = ProfileDocuments.Register(left.Path, documents);
        using var second = ProfileDocuments.Register(right.Path, peer);
        using var lease = ProfileLock.AcquireInstance(right.Path);
        Assert.IsNotNull(lease);
        var original = documents.List(left.Path).Single();
        Assert.IsFalse(ProfileLock.IsAbandoned(original));
        peer.FailRelease = true;
        Assert.ThrowsExactly<IOException>(lease.Dispose);
        Assert.IsTrue(ProfileLock.IsAbandoned(original));
        using (var replacement = ProfileLock.AcquireInstance(left.Path))
        {
            Assert.IsNotNull(replacement);
            Assert.AreNotEqual(original.Version, documents.Get(original.Path)!.Version);
        }
        Assert.IsEmpty(documents.List(left.Path));
        foreach (var invalid in new[] { "", "{}", """{"witness":"../other"}""", """{"pid":0,"acquiredUtc":"2000-01-01"}""" })
        {
            documents.Commit([new(original.Path, System.Text.Encoding.UTF8.GetBytes(invalid))]);
            Assert.ThrowsExactly<ProfileInUseException>(() => ProfileLock.AcquireInstance(right.Path));
        }
    }

    [TestMethod]
    public void LocalProfileStillUsesTheNativeWriterHandle()
    {
        using var temp = new TempFolder();
        var path = Path.Combine(temp.Path, "config.toml.lock");
        Assert.IsNull(ProfileLock.AcquireInstance(temp.Path));
        using (ProfileLock.Acquire(path, TimeSpan.Zero))
            Assert.IsFalse(LockFile.TryAcquire(path, out _));
        using var next = LockFile.Acquire(path, TimeSpan.Zero);
        Assert.IsTrue(File.Exists(path));
    }

    private sealed class TempFolder : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("CodeAlta-profile-lock-");
        public string Path => _root.FullName;
        public void Dispose() => _root.Delete(recursive: true);
    }

    // A second client sees the same documents via a different local profile path.
    private sealed class Peer(string root, string shared, IProfileDocuments store) : IProfileDocuments
    {
        internal bool FailRelease { get; set; }
        private string ToStore(string path) => Path.Combine(shared, Path.GetRelativePath(root, path));
        private ProfileDocument FromStore(ProfileDocument document)
            => document with { Path = Path.Combine(root, Path.GetRelativePath(shared, document.Path)) };

        public ProfileDocument? Get(string path) => store.Get(ToStore(path)) is { } document ? FromStore(document) : null;

        public IReadOnlyList<ProfileDocument> List(string prefix)
            => store.List(Path.TrimEndingDirectorySeparator(ToStore(prefix)) + Path.DirectorySeparatorChar).Select(FromStore).ToArray();

        public IReadOnlyList<string?> Commit(IReadOnlyList<ProfileChange> changes)
        {
            if (FailRelease && changes.Any(change => change.Content is null)) throw new IOException("Simulated outage.");
            return store.Commit(changes.Select(change => change with { Path = ToStore(change.Path) }).ToArray());
        }
    }
}
