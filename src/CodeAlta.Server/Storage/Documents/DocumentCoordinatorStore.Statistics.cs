using CodeAlta.Fleet.Protocol;
using CodeAlta.Fleet.Protocol.Api;

namespace CodeAlta.Server.Storage.Documents;

internal sealed partial class DocumentCoordinatorStore
{
    public ValueTask<StatisticsPublication> PublishStatisticsAsync(string deviceId, string organizationId, long sequence, string generation,
        IReadOnlyList<StatisticsSetRecord> sets, DateTimeOffset now, CancellationToken cancellationToken = default)
        => Write<StatisticsPublication>(tx =>
        {
            if (tx.Get<Publisher>(deviceId)?.Generation != generation) tx.Remove<StatisticsSet>("DeviceId", deviceId);
            tx.Put(new Publisher(deviceId, organizationId, generation, now));
            var outcomes = new List<(string, StatisticsSetOutcome)>();
            foreach (var set in sets)
            {
                var held = tx.Get<StatisticsSet>(deviceId, set.SessionId)?.Set;
                if (held is not null && set.Epoch < held.Epoch) outcomes.Add((set.SessionId, StatisticsSetOutcome.Stale));
                else if (held is not null && set.Epoch == held.Epoch && set.Version <= held.Version) outcomes.Add((set.SessionId, StatisticsSetOutcome.Unchanged));
                else
                {
                    tx.Put(new StatisticsSet(deviceId, organizationId, set with { Rows = CombineRows(set.Rows) }));
                    outcomes.Add((set.SessionId, StatisticsSetOutcome.Applied));
                }
            }
            var cursor = tx.Get<Cursors>(deviceId) ?? new Cursors(deviceId);
            if (sequence > cursor.Statistics) tx.Put(cursor with { Statistics = sequence });
            return new StatisticsPublication(Math.Max(sequence, cursor.Statistics), outcomes);
        }, cancellationToken);

    private static string RowKeys(FleetStatisticsRow row) => row.Keys is { Count: > 0 } keys ? string.Join('\u001f', keys) : "";

    private static FleetStatisticsRow[] CombineRows(IReadOnlyList<FleetStatisticsRow> rows)
        => rows.GroupBy(r => (r.Family, r.Quarter, Provider: r.Provider ?? "", Model: r.Model ?? "", Keys: RowKeys(r)))
            .Select(group => group.First() with
            {
                Measures = group.SelectMany(r => r.Measures).GroupBy(p => p.Key)
                    .ToDictionary(g => g.Key, g => FleetStatisticsFamilies.MaxMeasures.Contains(g.Key) ? g.Max(p => p.Value) : g.Sum(p => p.Value)),
            }).ToArray();

    public ValueTask<IReadOnlyList<string>> WithdrawStatisticsAsync(string deviceId, IReadOnlyList<string> sessionIds, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<IReadOnlyList<string>>(tx =>
        {
            var removed = new List<string>();
            foreach (var id in sessionIds.Distinct(StringComparer.Ordinal))
            {
                if (tx.Get<StatisticsSet>(deviceId, id) is not { } set) continue;
                tx.Delete(set);
                removed.Add(id);
            }
            if (removed.Count > 0) tx.Audit(audit with { Details = IdsDetails("sessions", removed) });
            return removed;
        }, cancellationToken);

    public ValueTask<IReadOnlyList<StatisticsSumRecord>> SumStatisticsAsync(StatisticsSumQuery query, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<StatisticsSumRecord>>(tx =>
        {
            if (query.Buckets.Count == 0 || query.Measures.Count == 0) return [];
            var devices = tx.Org<DeviceRecord>(query.OrganizationId).Where(d => query.OwnerPersonId is null || query.OwnerPersonId == d.OwnerPersonId)
                .Select(d => d.Id).ToHashSet();
            var sums = new Dictionary<StatisticsSumRecord, long>();
            var requested = query.Measures.ToHashSet();
            foreach (var set in tx.Org<StatisticsSet>(query.OrganizationId).Where(s => devices.Contains(s.DeviceId)))
            {
                foreach (var row in set.Set.Rows)
                {
                    foreach (var (measure, value) in row.Measures)
                    {
                        if (!requested.Contains((row.Family, measure))) continue;
                        for (var i = 0; i < query.Buckets.Count; i++)
                        {
                            var (from, to) = query.Buckets[i];
                            if (row.Quarter < from || row.Quarter >= to) continue;
                            var key = new StatisticsSumRecord(i, query.ByMachine ? set.DeviceId : null, query.ByProject ? set.Set.ProjectKey ?? "" : null,
                                query.ByProvider ? row.Provider ?? "" : null, query.ByModel ? row.Model ?? "" : null,
                                row.Family, measure, row.Family == FleetStatisticsFamilies.Cost ? RowKeys(row) : "", 0);
                            sums[key] = checked(sums.GetValueOrDefault(key) + value);
                        }
                    }
                }
            }
            return sums.Select(pair => pair.Key with { Value = pair.Value }).OrderBy(r => r.Bucket).ToArray();
        }, cancellationToken);

    public ValueTask<IReadOnlyList<StatisticsPublisherRecord>> ListStatisticsPublishersAsync(string organizationId, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<StatisticsPublisherRecord>>(tx =>
        {
            var sets = tx.Org<StatisticsSet>(organizationId).ToLookup(s => s.DeviceId);
            return tx.Org<Publisher>(organizationId).OrderBy(p => p.DeviceId, StringComparer.Ordinal)
                .Select(p => new StatisticsPublisherRecord(p.DeviceId, p.PublishedAt, sets[p.DeviceId].LongCount())).ToArray();
        }, cancellationToken);
}
