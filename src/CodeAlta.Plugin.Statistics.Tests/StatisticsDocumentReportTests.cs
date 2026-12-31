using CodeAlta.Core.Storage;
using CodeAlta.Plugin.Statistics.Facts;
using CodeAlta.Plugin.Statistics.Query;
using CodeAlta.Plugin.Statistics.Store;
using CodeAlta.Testing;

namespace CodeAlta.Plugin.Statistics.Tests;

[TestClass]
public sealed class StatisticsDocumentReportTests
{
    [TestMethod]
    public async Task QuarterDocuments_MatchSqliteRollupsAndSessionReportsAfterRestart()
    {
        await using var local = await QueryHarness.CreateAsync("Europe/Paris", sessions: 3, entries: 40);
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        using var registration = ProfileDocuments.Register(root, new InMemoryProfileDocuments());
        await using var remote = await StoreHarness.CreateAsync(local.TimeZone, root);
        foreach (var batch in local.Batches)
        {
            await remote.Store.ApplyAsync(new ApplyRequest
            {
                SessionId = batch.SessionId,
                Batch = batch,
                Cursor = new JournalCursor(100, null, new SessionFactsState()),
                FileLength = 100,
                FileStampTicks = 1,
            });
        }
        await remote.Store.SetMetaAsync(new Dictionary<string, string?> { ["history.choice"] = "all", ["history.done"] = "1" });
        await remote.ReopenAsync();

        var documents = new StatisticsQueries(remote.Store, local.Directory, local.Time);
        var sqlite = local.Queries;
        var request = new StatisticsRequest { Period = "2026-03-01..2026-10-31", Frequency = StatisticsFrequency.Month };
        foreach (var frequency in new[] { StatisticsFrequency.Day, StatisticsFrequency.Month, StatisticsFrequency.Year })
        {
            var range = request with { Frequency = frequency, Period = "2026-01-01..2026-12-31" };
            var expected = await sqlite.SeriesAsync(range, "tokens");
            var actual = await documents.SeriesAsync(range, "tokens");
            CollectionAssert.AreEqual(expected.Series.Single().Values.ToArray(), actual.Series.Single().Values.ToArray(), frequency.ToString());
        }

        // Test a session join, a case-insensitive provider filter and several measure types.
        var filtered = request with { Filter = new StatisticsFilter { Provider = "CODEX" } };
        var byProject = await sqlite.SeriesAsync(filtered, "requests", "project");
        var byDocumentProject = await documents.SeriesAsync(filtered, "requests", "project");
        CollectionAssert.AreEquivalent(byProject.Series.Select(line => (line.Key, line.Total)).ToArray(),
            byDocumentProject.Series.Select(line => (line.Key, line.Total)).ToArray());
        var summary = await sqlite.SummaryAsync(request);
        var documentSummary = await documents.SummaryAsync(request);
        CollectionAssert.AreEqual(summary.Tiles.Select(tile => (tile.Id, tile.Value)).ToArray(),
            documentSummary.Tiles.Select(tile => (tile.Id, tile.Value)).ToArray());
        var models = await sqlite.ModelsAsync(request);
        var documentModels = await documents.ModelsAsync(request);
        CollectionAssert.AreEquivalent(models.Rows.Select(row => (row.Provider, row.Model, row.Requests, row.HighestContextFill)).ToArray(),
            documentModels.Rows.Select(row => (row.Provider, row.Model, row.Requests, row.HighestContextFill)).ToArray());

        var session = await documents.SessionAsync("session-1", withChildren: true);
        Assert.IsNotNull(session);
        Assert.AreEqual("session-2", session.Children.Single().SessionId);
        var expectedSession = await sqlite.SessionAsync("session-1", withChildren: true);
        Assert.IsNotNull(expectedSession);
        Assert.AreEqual(expectedSession.Session.Tokens, session.Session.Tokens);
        CollectionAssert.AreEqual(expectedSession.Runs.ToArray(), session.Runs.ToArray());
        var runs = request with { Filter = new StatisticsFilter { Origin = "you" }, Limit = 2 };
        CollectionAssert.AreEqual((await sqlite.RunsAsync(runs, "longest")).Runs.ToArray(),
            (await documents.RunsAsync(runs, "longest")).Runs.ToArray());
        var records = request with { Filter = new StatisticsFilter { Session = "session-1" } };
        CollectionAssert.AreEquivalent((await sqlite.RecordsAsync(records)).Records.ToArray(),
            (await documents.RecordsAsync(records)).Records.ToArray());
        Assert.IsEmpty(Directory.GetFileSystemEntries(root));
    }
}
