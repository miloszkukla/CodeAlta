using CodeAlta.Core.Storage;
using CodeAlta.Plugin.Statistics.Store;
using CodeAlta.Testing;

namespace CodeAlta.Plugin.Statistics.Tests;

[TestClass]
public sealed class StatisticsStoreContractTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task StoreUsesTheApplicationProviderAndKeepsItsDataAcrossRestarts(bool documents)
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        using var registration = documents ? ProfileDocuments.Register(root, new InMemoryProfileDocuments()) : null;
        await using var harness = await StoreHarness.CreateAsync(root: root);
        IStatisticsStore store = harness.Store;
        await store.SetMetaAsync(Marker("saved"));

        if (documents)
        {
            Assert.IsInstanceOfType<DocumentStatisticsStore>(store);
            var meta = Path.Combine(harness.Application.DatabasePath, "plugins", "statistics_", "meta");
            Assert.IsNotEmpty(harness.Application.Documents!.ListMetadata(meta + Path.DirectorySeparatorChar));
            Assert.IsFalse(File.Exists(harness.Application.DatabasePath));
        }
        else
        {
            Assert.IsInstanceOfType<SqliteStatisticsStore>(store);
            Assert.AreEqual(StatisticsStore.SchemaVersion, await harness.Application.GetVersionAsync("plugin:statistics"));
            Assert.IsTrue(File.Exists(harness.Application.DatabasePath));
        }

        await harness.ReopenAsync();
        Assert.AreEqual("saved", await harness.Store.GetMetaAsync("marker"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EndingOneStoreLifetimeCancelsItsOperationsAndLeavesTheDatabaseUsable(bool documents)
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        using var registration = documents ? ProfileDocuments.Register(root, new InMemoryProfileDocuments()) : null;
        await using var harness = await StoreHarness.CreateAsync(root: root);
        using var lifetime = new CancellationTokenSource();
        IStatisticsStore store = StatisticsStore.Create(harness.Application, harness.Store.Days, lifetime: lifetime.Token);
        await store.SetMetaAsync(Marker("saved"));

        await lifetime.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(() => store.InitializeAsync(false, default).AsTask());
        await Assert.ThrowsAsync<OperationCanceledException>(() => store.GetAllMetaAsync().AsTask());
        await Assert.ThrowsAsync<OperationCanceledException>(() => store.SetMetaAsync(Marker("lost")).AsTask());
        Assert.AreEqual("saved", await harness.Store.GetMetaAsync("marker"));
    }

    [TestMethod]
    public async Task EndingTheStoreLifetimeCancelsAQueuedSqliteWrite()
    {
        await using var harness = await StoreHarness.CreateAsync();
        using var lifetime = new CancellationTokenSource();
        var store = StatisticsStore.Create(harness.Application, harness.Store.Days, lifetime: lifetime.Token);
        await store.InitializeAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = harness.Application.WriteAsync("other", async (_, _) =>
        {
            entered.SetResult();
            await release.Task;
        }).AsTask();
        try
        {
            await entered.Task.WithinAsync(TestTime.Seconds(10));
            var queued = store.SetMetaAsync(Marker("queued")).AsTask();
            Assert.IsFalse(queued.IsCompleted);
            await lifetime.CancelAsync();
            await Assert.ThrowsAsync<OperationCanceledException>(() => queued.WithinAsync(TestTime.Seconds(10)));
        }
        finally
        {
            release.TrySetResult();
            await holder.WithinAsync(TestTime.Seconds(10));
        }

        Assert.IsNull(await harness.Store.GetMetaAsync("marker"));
    }

    [TestMethod]
    [DataRow("read")]
    [DataRow("write")]
    [DataRow("another owner")]
    public async Task AnOpenStoreRecreatesItsSchemaAfterTheApplicationFileIsLost(string first)
    {
        await using var harness = await StoreHarness.CreateAsync();
        var database = harness.Application;
        var store = harness.Store;
        await store.SetMetaAsync(Marker("before"));
        var generation = database.Generation;
        File.Delete(database.DatabasePath);

        // The store stays open. Recovery can happen before the call or inside its first SQL operation.
        if (first == "another owner") await database.GetVersionAsync("other");
        if (first != "write") Assert.IsNull(await store.GetMetaAsync("marker"));
        await store.SetMetaAsync(Marker("after"));

        Assert.AreEqual(generation + 1, database.Generation);
        Assert.AreEqual(StatisticsStore.SchemaVersion, await database.GetVersionAsync("plugin:statistics"));
        Assert.AreEqual("after", await store.GetMetaAsync("marker"));
    }

    [TestMethod]
    public async Task AnOpenStoreReadsTheRestoredBackupAfterDatabaseDamage()
    {
        await using var harness = await StoreHarness.CreateAsync();
        await harness.Store.SetMetaAsync(Marker("backed up"));
        Assert.IsNotNull(await harness.Application.BackupAsync());
        await harness.Store.SetMetaAsync(Marker("later"));
        var damaged = Enumerable.Range(0, 8192).Select(static index => (byte)(index % 241)).ToArray();
        await File.WriteAllBytesAsync(harness.Application.DatabasePath, damaged);

        Assert.AreEqual("backed up", await harness.Store.GetMetaAsync("marker"));
        Assert.AreEqual(StatisticsStore.SchemaVersion, await harness.Application.GetVersionAsync("plugin:statistics"));
    }

    private static Dictionary<string, string?> Marker(string value) => new() { ["marker"] = value };
}
