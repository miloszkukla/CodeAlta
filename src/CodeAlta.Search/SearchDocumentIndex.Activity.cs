using CodeAlta.Core.Storage;

namespace CodeAlta.Search;

internal sealed partial class SearchDocumentIndex
{
    private sealed record Activity(long At, SearchOrigin Origin, string? SessionId, int Kinds, SearchMode Mode, int Hits,
        double WordsMilliseconds, double? MeaningMilliseconds, long Tokens);

    internal void RecordActivity(SearchActivityEntry entry, int kinds, CancellationToken token)
        => Write(batch =>
        {
            var cutoff = (entry.At - SearchIndexStore.ActivityRetention).ToUnixTimeMilliseconds();
            foreach (var old in documents.Query(Prefix("activity"), new ProfileFilter("At", cutoff, ProfileComparison.Less)))
                batch.Delete(old.Path);
            batch.Save(Prefix("activity") + Guid.NewGuid().ToString("N"),
                new Activity(entry.At.ToUnixTimeMilliseconds(), entry.Origin, entry.SessionId, kinds, entry.Mode, entry.Hits,
                    entry.WordsMilliseconds, entry.MeaningMilliseconds, entry.Tokens), "");
            return 0;
        }, token);

    internal SearchActivitySummary ActivitySince(DateTimeOffset since)
    {
        var entries = Query<Activity>("activity", new ProfileFilter("At", since.ToUnixTimeMilliseconds(), ProfileComparison.AtLeast))
            .OrderBy(e => e.At).Take(SearchIndexStore.MaximumActivityRows).ToArray();
        var days = entries.GroupBy(e => DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(e.At).LocalDateTime))
            .Select(g => new SearchActivityDay(g.Key, g.Count(e => e.Origin == SearchOrigin.Window),
                g.Count(e => e.Origin == SearchOrigin.Agent), g.Count(e => e.Origin == SearchOrigin.ToolSearch),
                g.Count(e => e.Origin == SearchOrigin.Other), g.Count(e => e.Hits == 0))).ToArray();
        return new(days, entries.Length, entries.Count(e => e.Hits == 0),
            SearchIndexStore.Median(entries.Select(e => e.WordsMilliseconds).ToList()),
            SearchIndexStore.Median(entries.Select(e => e.MeaningMilliseconds).OfType<double>().ToList()), entries.Sum(e => e.Tokens));
    }
}
