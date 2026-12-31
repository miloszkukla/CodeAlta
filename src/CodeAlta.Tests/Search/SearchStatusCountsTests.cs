using CodeAlta.Core.Storage;
using CodeAlta.Search;

namespace CodeAlta.Tests.Search;

/// <summary>The counts of the status: read once from the index, kept while it does not change, and right after every change.</summary>
[TestClass]
public sealed class SearchStatusCountsTests
{
    [TestMethod]
    public async Task DocumentSearch_QueriesTheStoredChunksWithoutLocalFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var path = Path.Combine(root, "data", "search.sqlite3");
        var documents = new InMemoryProfileDocuments();
        using var registration = ProfileDocuments.Register(root, documents);
        await using (var index = new SearchIndexStore(path))
        {
            await index.ApplyAsync(new SearchSourceUpdate(Source("docs"), [Doc("doc:a", "worktree cleanup")]) { Complete = true });
        }

        await using var reopened = new SearchIndexStore(path);
        Assert.HasCount(1, await reopened.SearchWordsAsync("worktree", new SearchScope(), 5, CancellationToken.None));
        Assert.AreEqual(1L, (await reopened.CountTermsAsync(["worktree"], CancellationToken.None)).Documents["worktree"]);
        Assert.IsGreaterThan(0L, reopened.FileSize());
        Assert.IsFalse(Directory.Exists(root));
    }

    [TestMethod]
    public async Task DocumentSearch_UpdatesTheIndexAtomicallyAndEnforcesTheScopeBeforeLimitingHits()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var path = Path.Combine(root, "data", "search.sqlite3");
        var documents = new InMemoryProfileDocuments();
        using var registration = ProfileDocuments.Register(root, documents);
        await using var first = new SearchIndexStore(path);
        await using var second = new SearchIndexStore(path);
        var now = DateTimeOffset.UtcNow;
        var source = Source("journal:s1");
        await first.ApplyAsync(new(source, [Message("msg:s1/1", "SessionJournalReader restores history", "s1", "p1", now)]));
        Assert.AreEqual(1L, (await second.CountAsync()).Chunks);
        await Task.WhenAll(
            first.ApplyAsync(new(Source("journal:s2"), [Message("msg:s2/1", "Restores the history", "s2", "p2", now)])).AsTask(),
            second.ApplyAsync(new(Source("memory"), [new("memory:user/name", SearchKind.Memory, "History", "private fact", now)])).AsTask());
        Assert.AreEqual(2L, (await second.CountAsync()).Chunks);
        Assert.HasCount(2, await second.ListSourcesAsync("journal:"));
        Assert.HasCount(1, await second.SearchWordsAsync("session reader", new SearchScope(), 5, default));
        Assert.HasCount(1, await second.SearchWordsAsync("\"restores history\"", new SearchScope(), 5, default));
        Assert.IsEmpty(await second.SearchWordsAsync("private", new SearchScope(), 5, default));
        Assert.HasCount(1, await second.SearchWordsAsync("private", new SearchScope { AuthorizedMemoryScopeKeys = new HashSet<string> { "user" } }, 5, default));
        var match = (await second.SearchWordsAsync("histo", new SearchScope { ProjectId = "P2" }, 1, default, prefixLastTerm: true)).Single();
        Assert.AreEqual("msg:s2/1", (await second.GetItemsAsync([match.ItemId], default)).Single().Value.Ref);
        Assert.IsNotEmpty(SearchText.ReadSnippet(match.Snippet).Marks);
        await first.RetitleSessionAsync("s1", "Renamed");
        Assert.HasCount(1, await second.SearchWordsAsync("renamed", new SearchScope(), 1, default));
        await first.ApplyAsync(new(source, [Message("msg:s1/1", "replacement", "s1", "p1", now)]) { Complete = true });
        Assert.IsEmpty(await second.SearchWordsAsync("reader", new SearchScope(), 5, default));
        Assert.AreEqual(1, await second.DeleteContentAsync("p2", null));
        Assert.IsNull(await first.GetSourceAsync("journal:s2"));
        Assert.IsNull(await first.GetItemAsync("msg:s2/1", default));
        await second.DeleteSourcesAsync(["journal:s1"]);
        Assert.IsEmpty((await first.CountAsync()).Items);
        Assert.IsFalse(Directory.Exists(root));
    }

    [TestMethod]
    public async Task DocumentSearch_SharesVectorUpdatesAndActivityAcrossReopens()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var path = Path.Combine(root, "data", "search.sqlite3");
        using var registration = ProfileDocuments.Register(root, new InMemoryProfileDocuments());
        await using var writer = new SearchIndexStore(path);
        await writer.ApplyAsync(new(Source("docs"), [Doc("doc:a", "same"), Doc("doc:b", "same")]));
        var set = await writer.OpenVectorSetAsync(new("model", "v1", 4, "", "test"));
        await using var reader = new SearchIndexStore(path);
        await using var meaning = new SearchMeaningIndex(reader);
        await meaning.LoadAsync();
        Assert.AreEqual(0, meaning.Count);
        var work = (await writer.ListMissingVectorsAsync(set.Id, 10)).Single();
        await writer.PutVectorsAsync(set.Id, [new(work.EmbedHash, new float[] { 1, 0, 0, 0 })]);
        await meaning.SyncAsync();
        Assert.AreEqual(2, meaning.Count);
        Assert.AreEqual(new SearchVectorCoverage(2, 2), await reader.GetVectorCoverageAsync(set.Id));
        await writer.ApplyAsync(new(Source("docs"), [Doc("doc:b", "changed")]) { Complete = true });
        await meaning.SyncAsync();
        Assert.AreEqual(0, meaning.Count);
        Assert.AreEqual(1, await writer.CompactVectorsAsync());
        var now = DateTimeOffset.UtcNow;
        var entry = new SearchActivityEntry(now, SearchOrigin.Agent, null, null, SearchMode.Keyword, 1, 12, 4, 17);
        await writer.RecordActivityAsync(entry with { At = now.AddDays(-91) });
        await writer.RecordActivityAsync(entry);
        var summary = await reader.GetActivityAsync(DateTimeOffset.UnixEpoch);
        Assert.AreEqual((1, 17L), (summary.Searches, summary.Tokens));
        await writer.ClearAsync();
        Assert.IsNull(await reader.GetActiveVectorSetAsync());
        Assert.IsEmpty(await reader.ListSourcesAsync(""));
        Assert.AreEqual(0, (await reader.GetActivityAsync(DateTimeOffset.UnixEpoch)).Searches);
        Assert.IsFalse(Directory.Exists(root));
    }

    [TestMethod]
    public async Task Status_ReadsTheCountsOnce_UntilTheIndexChanges_AndStaysRightAfterEachChange()
    {
        await using var fixture = new SearchFixture();
        var store = fixture.Store;
        var now = DateTimeOffset.UtcNow;
        await store.ApplyAsync(new SearchSourceUpdate(Source("docs"), [Doc("doc:a", "worktree cleanup"), Doc("doc:b", "provider settings")]) { Complete = true });
        await store.ApplyAsync(new SearchSourceUpdate(Source("journal:s1"),
        [
            Message("msg:s1/1", "the scroll jumps", "s1", "p1", now),
            Message("msg:s1/2", "it keeps the anchor", "s1", "p1", now, SearchRole.Assistant),
        ]) { Complete = true });

        // The page asks several times at once when it starts: one read answers them all.
        var reads = store.CountReads;
        var statuses = await Task.WhenAll(Enumerable.Range(0, 7).Select(_ => fixture.Service.GetStatusAsync()));
        Assert.AreEqual(reads + 1, store.CountReads, "seven status calls at once read the counts once");
        Assert.IsTrue(statuses.All(status => status.Counts.Chunks == statuses[0].Counts.Chunks && status.Counts.Sessions == 1));
        await fixture.Service.GetStatusAsync();
        await store.CountAsync();
        Assert.AreEqual(reads + 1, store.CountReads, "nor again while the index does not change");
        await AssertSameAsync(store, statuses[0].Counts);

        // What leaves the counts as they are reads nothing: a check that found nothing new, the same texts written again, a rename.
        reads = store.CountReads;
        await store.SaveSourceAsync(Source("docs"));
        await store.ApplyAsync(new SearchSourceUpdate(Source("docs"), [Doc("doc:a", "worktree cleanup"), Doc("doc:b", "provider settings")]) { Complete = true });
        await store.RetitleSessionAsync("s1", "Renamed");
        await fixture.Service.GetStatusAsync();
        Assert.AreEqual(reads, store.CountReads);

        // Each change is in the next answer.
        await store.ApplyAsync(new SearchSourceUpdate(Source("docs"), [Doc("doc:a", "worktree cleanup"), Doc("doc:b", "provider settings"), Doc("doc:c", "release notes")]) { Complete = true });
        Assert.AreEqual(3, (await AssertSameAsync(store, (await fixture.Service.GetStatusAsync()).Counts)).Items[SearchKind.Doc]);
        await store.ApplyAsync(new SearchSourceUpdate(Source("journal:s1"),
        [
            Message("msg:s1/1", "the scroll jumps", "s1", "p2", now),
            Message("msg:s1/2", "it keeps the anchor", "s1", "p2", now, SearchRole.Assistant),
        ]) { Complete = true });
        Assert.AreEqual(2, (await AssertSameAsync(store, await store.CountAsync())).Projects["p2"], "an item moved to another project");
        await store.ApplyAsync(new SearchSourceUpdate(Source("journal:s2"), [Message("msg:s2/1", "a second session", "s2", "p1", now.AddDays(-2))]) { Complete = true });
        var counts = await AssertSameAsync(store, await store.CountAsync());
        Assert.AreEqual((2, 2), (counts.Sessions, counts.Days.Count));
        await store.DeleteSourcesAsync(["journal:s2"]);
        Assert.AreEqual(1, (await AssertSameAsync(store, await store.CountAsync())).Sessions, "a session deleted");
        await store.DeleteContentAsync("p2", null);
        Assert.AreEqual(0, (await AssertSameAsync(store, await store.CountAsync())).Sessions, "a project kept out");
        await store.ClearAsync();
        counts = await AssertSameAsync(store, await store.CountAsync());
        Assert.AreEqual((0, 0L), (counts.Items.Count, counts.Chunks), "a reset");
    }

    [TestMethod]
    public async Task TheChunksOfTheWholeIndex_AreCountedOnTheirIndex_WithoutReadingTheItems()
    {
        await using var fixture = new SearchFixture();
        var store = fixture.Store;
        var now = DateTimeOffset.UtcNow;
        // Items whose rows fill hundreds of pages: long titles, as the messages of real sessions have.
        var title = new string('t', 900);
        await store.ApplyAsync(new SearchSourceUpdate(Source("journal:s1"),
            [.. Enumerable.Range(0, 1500).Select(i => Message($"msg:s1/{i}", $"message {i} about the start", "s1", i % 2 == 0 ? "p1" : "p2", now) with { Title = title })]) { Complete = true });
        var counts = await store.CountAsync();
        Assert.AreEqual(1500, counts.Chunks);
        Assert.AreEqual(750, (await store.CountAsync(new SearchScope { ProjectId = "p1" }, null)).Chunks, "a scope still counts its own chunks");

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(fixture.Root, "data", "search.sqlite3")}");
        connection.Open();
        using var command = SearchIndexStore.ChunkCountCommand(connection, new SearchScope());
        Assert.AreEqual(1500L, Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture));
        SQLitePCL.raw.sqlite3_db_status(connection.Handle, SQLitePCL.raw.SQLITE_DBSTATUS_CACHE_MISS, out var pages, out _, 0);
        // Joined to the items, the count read every item page: over 300 of them here.
        Assert.IsLessThan(30, pages, $"{pages} pages read to count the chunks");
    }

    // The counts kept are those a read of the tables gives now.
    private static async Task<SearchIndexCounts> AssertSameAsync(SearchIndexStore store, SearchIndexCounts kept)
    {
        var read = await store.CountAsync(new SearchScope(), null);
        CollectionAssert.AreEquivalent(read.Items.ToList(), kept.Items.ToList());
        CollectionAssert.AreEquivalent(read.Projects.ToList(), kept.Projects.ToList());
        CollectionAssert.AreEqual(read.Days.ToList(), kept.Days.ToList());
        Assert.AreEqual((read.Chunks, read.Sessions), (kept.Chunks, kept.Sessions));
        Assert.IsGreaterThan(0, kept.Bytes);
        return kept;
    }

    private static SearchSourceState Source(string key) => new(key, "1", null, null, 0, null, DateTimeOffset.UtcNow);

    private static SearchDocument Doc(string reference, string text) => new(reference, SearchKind.Doc, "Title", text, new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero));

    private static SearchDocument Message(string reference, string text, string session, string project, DateTimeOffset at, SearchRole role = SearchRole.User)
        => new(reference, SearchKind.Message, "Session", text, at) { SessionId = session, ProjectId = project, Role = role, RunId = "r1" };
}
