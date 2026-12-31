using CodeAlta.Core.Storage;
using CodeAlta.Plugin.Statistics.Facts;
using CodeAlta.Plugin.Statistics.Query;
using CodeAlta.Plugin.Statistics.Store;
using CodeAlta.Testing;

namespace CodeAlta.Plugin.Statistics.Tests;

[TestClass]
public sealed class StatisticsDocumentTests
{
    [TestMethod]
    public async Task DocumentCatchUp_ReportsPublicationAndArchiveSurviveRestartWithoutSql()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        using var registration = ProfileDocuments.Register(root, new InMemoryProfileDocuments());
        await using var harness = await StoreHarness.CreateAsync(root: root, archives: true);
        var batch = SyntheticFacts.Batch(new Random(5), "session-1", SyntheticFacts.SpringStart, 200 * 96, 40);
        ApplyRequest Write(bool replace) => new()
        {
            SessionId = batch.SessionId,
            Replace = replace,
            Batch = batch,
            Cursor = new JournalCursor(100, null, new SessionFactsState()),
            FileLength = 100,
            FileStampTicks = 1,
        };
        var store = harness.Store;
        await store.ApplyAsync(Write(false));
        Assert.AreEqual(1, await store.CountSessionsAsync(default));
        var journals = Path.Combine(harness.Application.DatabasePath, "plugins", harness.Store.Prefix, "journal");
        Assert.HasCount(1, harness.Application.Documents!.ListMetadata(journals + Path.DirectorySeparatorChar));
        var revision = (await store.ListRevisionsAsync())[batch.SessionId];
        var published = await store.ReadPublishedRowsAsync(batch.SessionId, int.MinValue);
        Assert.IsNotEmpty(published);
        await store.ApplyAsync(Write(true));
        await harness.ReopenAsync();
        store = harness.Store;
        Assert.AreEqual(revision, (await store.ListRevisionsAsync())[batch.SessionId]);
        Assert.AreEqual(100L, (await store.GetJournalAsync(batch.SessionId))!.Offset);
        Assert.AreEqual(published.Count, (await store.ReadPublishedRowsAsync(batch.SessionId, int.MinValue)).Count);

        var queries = new StatisticsQueries(store, new FakeProjectDirectory(), new ManualTime(EngineHarness.Now));
        var request = new StatisticsRequest { Period = "2026-01-01..2026-12-31", Frequency = StatisticsFrequency.Month };
        var result = await queries.SeriesAsync(request, "tokens");
        Assert.AreEqual(QueryHarness.Tokens(batch).Sum(item => item.Item2), result.Series.Single().Total, 0.001);
        await store.SaveArchiveAsync(batch.SessionId, null, default);
        await store.MarkDeletedAsync([batch.SessionId]);
        await store.ResetAsync();
        Assert.IsTrue((await store.GetJournalAsync(batch.SessionId))!.Deleted);
        Assert.AreEqual(published.Count, (await store.ReadPublishedRowsAsync(batch.SessionId, int.MinValue)).Count);
        Assert.IsFalse(File.Exists(harness.Application.DatabasePath));
        Assert.IsEmpty(Directory.GetFileSystemEntries(root));
    }
}
