using CodeAlta.Core.Storage;
using CodeAlta.Plugin.Statistics.Facts;
using CodeAlta.Plugin.Statistics.Store;
using CodeAlta.Testing;

namespace CodeAlta.Plugin.Statistics.Tests;

[TestClass]
public sealed class StatisticsDocumentConcurrencyTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task IndependentSessions_CommitAcrossAnOverlappingWriterWithoutReplayingTheCallback(bool ravenDb)
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        using var registration = StatisticsTestStorage.Open(root, ravenDb);
        await using var harness = await StoreHarness.CreateAsync(root: root);
        var store = harness.Store;
        var peer = await store.ReadAsync(sql => sql.Documents!);
        peer.Put("session", new StatisticsRow { ["session_id"] = "right" });
        peer.Put("meta", new StatisticsRow { ["key"] = "data.updated_ms", ["value"] = "20" });
        peer.Put("meta", new StatisticsRow { ["key"] = "history.complete_from_day", ["value"] = "20260319" });

        var calls = 0;
        await store.WriteAsync(sql =>
        {
            calls++;
            var docs = sql.Documents!;
            docs.RemoveSession("left", []);
            docs.Put("session", new StatisticsRow { ["session_id"] = "left" });
            docs.Put("meta", new StatisticsRow { ["key"] = "data.updated_ms", ["value"] = "10" });
            docs.Put("meta", new StatisticsRow { ["key"] = "history.complete_from_day", ["value"] = "20260320" });
            peer.Commit();
        });

        Assert.AreEqual(1, calls);
        Assert.HasCount(2, await store.ReadAsync(sql => sql.Documents!.Rows("session")));
        Assert.AreEqual("20", await store.GetMetaAsync("data.updated_ms"));
        Assert.AreEqual("20260319", await store.GetMetaAsync("history.complete_from_day"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SameSessionAndUnboundedScans_RejectInsertsEvenWhenTheWritesTouchDifferentRows(bool ravenDb)
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        using var registration = StatisticsTestStorage.Open(root, ravenDb);
        await using var harness = await StoreHarness.CreateAsync(root: root);
        var store = harness.Store;
        var scoped = await store.ReadAsync(sql => sql.Documents!);
        var global = await store.ReadAsync(sql => sql.Documents!);
        scoped.RemoveSession("left", []);
        scoped.Put("session", new StatisticsRow { ["session_id"] = "left" });
        Assert.IsEmpty(global.Rows("run"));
        global.Put("session", new StatisticsRow { ["session_id"] = "right" });

        await store.WriteAsync(sql => sql.Documents!.Put("run", new StatisticsRow { ["session_id"] = "left", ["run_id"] = "1" }));

        Assert.ThrowsExactly<ProfileConflictException>(scoped.Commit);
        Assert.ThrowsExactly<ProfileConflictException>(global.Commit);
        Assert.IsEmpty(await store.ReadAsync(sql => sql.Documents!.Rows("session")));
        Assert.HasCount(1, await store.ReadAsync(sql => sql.Documents!.Rows("run")));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CatchUp_ProtectsTheIntervalBetweenReadingACursorAndApplyingItsFacts(bool ravenDb)
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        using var registration = StatisticsTestStorage.Open(root, ravenDb);
        await using var harness = await StoreHarness.CreateAsync(root: root);
        var store = harness.Store;
        var left = await store.ReadCursorAsync("left", default);
        var right = await store.ReadCursorAsync("right", default);
        Assert.IsNull(left.Row);
        Assert.IsNotNull(left.Revision);

        var saved = await store.ApplyAsync(Request("left", left.Revision, 10));
        await store.ApplyAsync(Request("right", right.Revision, 20));
        await store.ApplyAsync(Request("left", saved.CommittedRevision, 30));
        await Assert.ThrowsExactlyAsync<ProfileConflictException>(() => store.ApplyAsync(Request("left", left.Revision, 10)).AsTask());
        await Assert.ThrowsExactlyAsync<ProfileConflictException>(() => store.MarkDeletedAsync(["left"], saved.CommittedRevision, default).AsTask());

        Assert.AreEqual(30L, (await store.GetJournalAsync("left"))!.Offset);
        Assert.IsFalse((await store.GetJournalAsync("left"))!.Deleted);
        Assert.AreEqual(20L, (await store.GetJournalAsync("right"))!.Offset);
        await store.ResetAsync();
        await Assert.ThrowsExactlyAsync<ProfileConflictException>(() => store.ApplyAsync(Request("left", saved.CommittedRevision, 30)).AsTask());
        Assert.IsEmpty(await store.ListJournalsAsync());
        Assert.IsNull(await store.GetMetaAsync("history.complete_from_day"));
    }

    [TestMethod]
    public async Task Reset_CannotLoseAnInsertDuringPreparationOrAfterEnumeration()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var provider = new InterleavingDocuments();
        using var registration = ProfileDocuments.Register(root, provider);
        await using var harness = await StoreHarness.CreateAsync(root: root);
        var store = harness.Store;
        var peer = await store.ReadAsync(sql => sql.Documents!);
        peer.Put("session", new StatisticsRow { ["session_id"] = "during-preparation" });
        provider.BeforeList = peer.Commit;
        await Assert.ThrowsExactlyAsync<ProfileConflictException>(() => store.ResetAsync().AsTask());

        var reset = await store.ReadAsync(sql => sql.Documents!);
        reset.Clear();
        await store.WriteAsync(sql => sql.Documents!.Put("session", new StatisticsRow { ["session_id"] = "after-scan" }));
        Assert.ThrowsExactly<ProfileConflictException>(reset.Commit);
        Assert.HasCount(2, await store.ReadAsync(sql => sql.Documents!.Rows("session")));

        var stale = await store.ReadAsync(sql => sql.Documents!);
        stale.Put("session", new StatisticsRow { ["session_id"] = "stale" });
        await store.ResetAsync();
        Assert.ThrowsExactly<ProfileConflictException>(stale.Commit);
        Assert.IsEmpty(await store.ReadAsync(sql => sql.Documents!.Rows("session")));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Report_RetriesInsteadOfReturningRowsFromTwoRevisions(bool ravenDb)
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        using var registration = StatisticsTestStorage.Open(root, ravenDb);
        await using var harness = await StoreHarness.CreateAsync(root: root);
        var store = harness.Store;
        var peer = await store.ReadAsync(sql => sql.Documents!);
        peer.Put("session", new StatisticsRow { ["session_id"] = "left" });
        peer.Put("run", new StatisticsRow { ["session_id"] = "left", ["run_id"] = "1" });
        var attempts = 0;
        var result = await store.ReadAsync(sql =>
        {
            var sessions = sql.Documents!.Rows("session").Count;
            if (++attempts == 1) peer.Commit();
            return (sessions, sql.Documents.Rows("run").Count);
        });
        Assert.AreEqual(2, attempts);
        Assert.AreEqual((1, 1), result);
    }

    private static ApplyRequest Request(string session, long? revision, long offset) => new()
    {
        SessionId = session,
        Batch = SyntheticFacts.Batch(new Random(5), session, SyntheticFacts.SpringStart, 96, 4),
        Cursor = new JournalCursor(offset, null, new SessionFactsState()),
        CursorRevision = revision,
        FileLength = offset,
        FileStampTicks = 1,
        Meta = new Dictionary<string, string> { ["history.complete_from_day"] = "20260320" },
    };

    private sealed class InterleavingDocuments : IProfileDocuments
    {
        private readonly InMemoryProfileDocuments _inner = new();
        internal Action? BeforeList { get; set; }

        public ProfileDocument? Get(string path) => _inner.Get(path);
        public IReadOnlyList<string?> Commit(IReadOnlyList<ProfileChange> changes) => _inner.Commit(changes);
        public IReadOnlyList<ProfileDocument> List(string prefix)
        {
            var callback = BeforeList;
            BeforeList = null;
            callback?.Invoke();
            return _inner.List(prefix);
        }
    }
}
