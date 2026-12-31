using CodeAlta.Fleet.Protocol;
using CodeAlta.Fleet.Protocol.Api;

namespace CodeAlta.Server.Storage.Documents;

internal sealed partial class DocumentCoordinatorStore
{
    public ValueTask<IReadOnlyList<BudgetRecord>> ListBudgetsAsync(string organizationId, string? ownerPersonId, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<BudgetRecord>>(tx =>
        {
            return tx.Org<BudgetRecord>(organizationId).Where(b => ownerPersonId is null || b.OwnerPersonId == ownerPersonId)
                .OrderBy(b => b.Id, StringComparer.Ordinal).ToArray();
        }, cancellationToken);

    public ValueTask<BudgetRecord?> GetBudgetAsync(string organizationId, string id, CancellationToken cancellationToken = default)
        => Read<BudgetRecord?>(tx => tx.Get<BudgetRecord>(id) is { } held && held.OrganizationId == organizationId ? held : null, cancellationToken);

    public ValueTask<bool> PutBudgetAsync(BudgetRecord budget, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<bool>(tx =>
        {
            var held = tx.Get<BudgetRecord>(budget.Id);
            if (held is not null && (held.OrganizationId != budget.OrganizationId || held.OwnerPersonId != budget.OwnerPersonId || held.Number >= budget.Number)) return false;
            if (held is null && budget.Removed) return false;
            tx.Put(budget);
            tx.Audit(audit);
            return true;
        }, cancellationToken);

    public ValueTask<IReadOnlyDictionary<string, long>> SumBudgetUsageAsync(BudgetUsageQuery query, CancellationToken cancellationToken = default)
        => Read<IReadOnlyDictionary<string, long>>(tx => SumUsage(tx, query), cancellationToken);

    private static IReadOnlyDictionary<string, long> SumUsage(CoordinatorTransaction tx, BudgetUsageQuery query)
    {
        var devices = tx.Org<DeviceRecord>(query.OrganizationId).Where(d => CountsFor(tx, d, query)).Select(d => d.Id).ToHashSet();
        var totals = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var set in tx.Org<StatisticsSet>(query.OrganizationId))
        {
            if (!devices.Contains(set.DeviceId)) continue;
            var matches = query.ScopeKind switch
            {
                FleetBudgetScopeKinds.Machine => set.DeviceId == query.ScopeId,
                FleetBudgetScopeKinds.Project => set.Set.ProjectKey == (query.ScopeId ?? ""),
                FleetBudgetScopeKinds.Space => set.Set.SpaceKey == (query.ScopeId ?? ""),
                FleetBudgetScopeKinds.Person => true,
                _ => false,
            };
            if (!matches) continue;
            foreach (var row in set.Set.Rows)
            {
                if (row.Quarter < query.FromQuarter || row.Quarter >= query.ToQuarter) continue;
                var value = query.Measure == FleetBudgetMeasures.Cost
                    ? row.Family == FleetStatisticsFamilies.Cost && RowKeys(row) is "" or "usd" ? row.Measures.GetValueOrDefault("total_micro") : 0
                    : row.Family == FleetStatisticsFamilies.Usage ? checked(row.Measures.GetValueOrDefault("input_tokens") + row.Measures.GetValueOrDefault("output_tokens")) : 0;
                totals[set.DeviceId] = checked(totals.GetValueOrDefault(set.DeviceId) + value);
            }
        }
        return totals.Where(pair => pair.Value != 0).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
    }

    private static bool CountsFor(CoordinatorTransaction tx, DeviceRecord device, BudgetUsageQuery query)
    {
        var owner = device.Kind == FleetDeviceKinds.Node ? tx.Get<ResourceOwnerRecord>(device.OrganizationId, FleetResourceKinds.Machine, device.Id) : null;
        var personal = query.ScopeKind == FleetBudgetScopeKinds.Person;
        return owner?.OwnerKind switch
        {
            FleetPrincipalKinds.Team => !personal && tx.Get<TeamRecord>(owner.OwnerId) is { DissolvedAt: null }
                && tx.Get<TeamMemberRecord>(owner.OwnerId, query.OwnerPersonId)?.Role == FleetTeamRoles.Maintainer,
            FleetPrincipalKinds.Organization => !personal && tx.Get<PersonRecord>(query.OwnerPersonId) is { IsActive: true, Role: PersonRoles.Owner or PersonRoles.Admin } person
                && person.OrganizationId == device.OrganizationId,
            FleetPrincipalKinds.Person => owner.OwnerId == query.OwnerPersonId,
            _ => device.OwnerPersonId == query.OwnerPersonId,
        };
    }

    private static IReadOnlyDictionary<string, long> Allowances(CoordinatorTransaction tx, string id, long period)
        => tx.Find<Allowance>("BudgetId", id).Where(a => a.PeriodStart == period).ToDictionary(a => a.DeviceId, a => a.Granted, StringComparer.Ordinal);

    public ValueTask<IReadOnlyDictionary<string, long>> ListAllowancesAsync(string budgetId, long periodStart, CancellationToken cancellationToken = default)
        => Read<IReadOnlyDictionary<string, long>>(tx => Allowances(tx, budgetId, periodStart), cancellationToken);

    public ValueTask<(long Granted, bool Exhausted)> GrantAllowanceAsync(BudgetAllowanceAsk ask, DateTimeOffset now, CancellationToken cancellationToken = default)
        => Write<(long Granted, bool Exhausted)>(tx =>
        {
            var granted = Allowances(tx, ask.BudgetId, ask.PeriodStart);
            var used = SumUsage(tx, ask.Usage);
            var (holds, exhausted) = Services.BudgetAllowances.Grant(ask.Limit, granted, used, ask.DeviceId, ask.Spent, ask.Needed, ask.Share);
            if (holds != granted.GetValueOrDefault(ask.DeviceId)) tx.Put(new Allowance(ask.BudgetId, ask.PeriodStart, ask.DeviceId, holds, now));
            return (holds, exhausted);
        }, cancellationToken);

    public ValueTask<BudgetHoldRecord> RequestBudgetHoldAsync(BudgetHoldRecord hold, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<BudgetHoldRecord>(tx =>
        {
            var held = tx.Find<BudgetHoldRecord>("BudgetId", hold.BudgetId).FirstOrDefault(h => h.MachineId == hold.MachineId && h.RunId == hold.RunId);
            if (held is not null) return held;
            if (tx.Get<BudgetHoldRecord>(hold.Id) is not null) throw new InvalidOperationException("Duplicate budget hold.");
            tx.Put(hold);
            tx.Audit(audit);
            return hold;
        }, cancellationToken);

    public ValueTask<BudgetHoldRecord?> GetBudgetHoldAsync(string organizationId, string id, CancellationToken cancellationToken = default)
        => Read<BudgetHoldRecord?>(tx => tx.Get<BudgetHoldRecord>(id) is { } hold && hold.OrganizationId == organizationId ? hold : null, cancellationToken);

    public ValueTask<IReadOnlyList<BudgetHoldRecord>> ListBudgetHoldsAsync(string organizationId, IReadOnlyCollection<string> budgetIds, int limit,
        CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<BudgetHoldRecord>>(tx =>
        {
            return tx.Org<BudgetHoldRecord>(organizationId).Where(h => budgetIds.Contains(h.BudgetId))
                .OrderByDescending(h => h.RequestedAt).ThenBy(h => h.Id, StringComparer.Ordinal).Take(limit).ToArray();
        }, cancellationToken);

    public ValueTask<bool> DecideBudgetHoldAsync(string organizationId, string id, string status, string? payload, string? signature, string deviceId, DateTimeOffset at,
        AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<bool>(tx =>
        {
            if (tx.Get<BudgetHoldRecord>(id) is not { Status: "waiting" } hold || hold.OrganizationId != organizationId) return false;
            tx.Put(hold with { Status = status, ContinuePayload = payload, ContinueSignature = signature, DecidedByDeviceId = deviceId, DecidedAt = at });
            tx.Audit(audit);
            return true;
        }, cancellationToken);

    public ValueTask<bool> AddNotificationAsync(NotificationRecord notification, CancellationToken cancellationToken = default)
        => Write<bool>(tx =>
        {
            if (tx.Find<NotificationRecord>("PersonId", notification.PersonId).Any(n => n.OrganizationId == notification.OrganizationId && n.DedupeKey == notification.DedupeKey)
                || tx.Get<NotificationRecord>(notification.Id) is not null) return false;
            tx.Put(notification);
            return true;
        }, cancellationToken);

    public ValueTask<IReadOnlyList<NotificationRecord>> ListNotificationsAsync(string organizationId, string personId, int limit, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<NotificationRecord>>(tx =>
        {
            return tx.Find<NotificationRecord>("PersonId", personId).Where(n => n.OrganizationId == organizationId)
                .OrderByDescending(n => n.CreatedAt).ThenBy(n => n.Id, StringComparer.Ordinal).Take(limit).ToArray();
        }, cancellationToken);

    public ValueTask<bool> ReadNotificationAsync(string organizationId, string personId, string id, DateTimeOffset at, CancellationToken cancellationToken = default)
        => Write<bool>(tx =>
        {
            if (tx.Get<NotificationRecord>(id) is not { } notification || notification.PersonId != personId || notification.OrganizationId != organizationId) return false;
            if (notification.ReadAt is null) tx.Put(notification with { ReadAt = at });
            return true;
        }, cancellationToken);

    public ValueTask ResolveNotificationsAsync(IReadOnlyCollection<string> ids, DateTimeOffset at, CancellationToken cancellationToken = default)
        => Write(tx =>
        {
            foreach (var id in ids)
                if (tx.Get<NotificationRecord>(id) is { ResolvedAt: null } notification) tx.Put(notification with { ResolvedAt = at });
        }, cancellationToken);

    public ValueTask<(IReadOnlyList<MachineHealthRecord> Current, IReadOnlyList<MachineHealthRecord> Ended)> ReportHealthAsync(string deviceId,
        IReadOnlyList<(string Kind, string Subject, string? Detail)> problems, IReadOnlyCollection<string> kinds, DateTimeOffset now, CancellationToken cancellationToken = default)
        => Write<(IReadOnlyList<MachineHealthRecord> Current, IReadOnlyList<MachineHealthRecord> Ended)>(tx =>
        {
            var held = tx.Find<MachineHealthRecord>("DeviceId", deviceId).ToDictionary(h => (h.Kind, h.Subject));
            var reported = problems.Select(p => (p.Kind, p.Subject)).ToHashSet();
            var ended = held.Values.Where(h => kinds.Contains(h.Kind) && !reported.Contains((h.Kind, h.Subject))).ToArray();
            foreach (var item in ended)
            {
                tx.Delete(item);
                held.Remove((item.Kind, item.Subject));
            }
            foreach (var (kind, subject, detail) in problems)
            {
                var item = held.TryGetValue((kind, subject), out var old)
                    ? old with { Detail = detail, LastSeen = now }
                    : new MachineHealthRecord(deviceId, kind, subject, detail, now, now, null);
                tx.Put(item);
                held[(kind, subject)] = item;
            }
            return (held.Values.OrderBy(h => h.Kind, StringComparer.Ordinal).ThenBy(h => h.Subject, StringComparer.Ordinal).ToArray(), ended);
        }, cancellationToken);

    public ValueTask SetHealthNotificationAsync(string deviceId, string kind, string subject, string notificationId, CancellationToken cancellationToken = default)
        => Write(tx =>
        {
            if (tx.Get<MachineHealthRecord>(deviceId, kind, subject) is { } problem) tx.Put(problem with { NotificationId = notificationId });
        }, cancellationToken);
}
