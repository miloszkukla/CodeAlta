using CodeAlta.Fleet.Protocol;
using CodeAlta.Fleet.Protocol.Api;

namespace CodeAlta.Server.Storage.Documents;

internal sealed partial class DocumentCoordinatorStore
{
    public ValueTask CreateHookAsync(HookRecord hook, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write(tx =>
        {
            if (tx.Get<HookRecord>(hook.HookId) is not null) throw new InvalidOperationException("Duplicate hook.");
            tx.Put(hook with { Pending = 0, LastReceivedAt = null });
            tx.Audit(audit);
        }, cancellationToken);

    public ValueTask<HookRecord?> GetHookAsync(string hookId, CancellationToken cancellationToken = default)
        => Read<HookRecord?>(tx => tx.Get<HookRecord>(hookId), cancellationToken);

    public ValueTask<IReadOnlyList<HookRecord>> ListHooksAsync(string organizationId, string ownerPersonId, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<HookRecord>>(tx =>
        {
            var pending = tx.Org<HookEventRecord>(organizationId).Where(e => e.State == HookEventStates.Pending).ToLookup(e => e.HookId);
            return tx.Find<HookRecord>("OwnerPersonId", ownerPersonId).Where(h => h.OrganizationId == organizationId)
                .OrderBy(h => h.CreatedAt).ThenBy(h => h.HookId, StringComparer.Ordinal).Select(h => h with { Pending = pending[h.HookId].Count() }).ToArray();
        }, cancellationToken);

    public ValueTask<bool> DeleteHookAsync(string organizationId, string hookId, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<bool>(tx =>
        {
            if (tx.Get<HookRecord>(hookId) is not { } hook || hook.OrganizationId != organizationId) return false;
            tx.Remove<HookEventRecord>("HookId", hookId);
            tx.Delete(hook);
            tx.Audit(audit);
            return true;
        }, cancellationToken);

    public ValueTask<(string DeliveryId, bool Duplicate)> AddHookEventAsync(HookEventRecord hookEvent, CancellationToken cancellationToken = default)
        => Write<(string DeliveryId, bool Duplicate)>(tx =>
        {
            var known = tx.Find<HookEventRecord>("HookId", hookEvent.HookId).FirstOrDefault(e => e.EventKey == hookEvent.EventKey);
            if (known is not null) return (known.DeliveryId, true);
            if (tx.Get<HookEventRecord>(hookEvent.DeliveryId) is not null) throw new InvalidOperationException("Duplicate hook delivery.");
            var hook = tx.Get<HookRecord>(hookEvent.HookId) ?? throw new InvalidOperationException("Missing hook.");
            tx.Put(hookEvent with { Message = null, AnsweredAt = null });
            tx.Put(hook with { LastReceivedAt = hookEvent.ReceivedAt });
            return (hookEvent.DeliveryId, false);
        }, cancellationToken);

    public ValueTask<IReadOnlyList<HookEventRecord>> ListPendingHookEventsAsync(string organizationId, string machineId, DateTimeOffset now, int limit,
        CancellationToken cancellationToken = default)
        => ListPendingHookEventsAsync(organizationId, machineId, now, DateTimeOffset.MinValue, "", limit, cancellationToken);

    public ValueTask<IReadOnlyList<HookEventRecord>> ListPendingHookEventsAsync(string organizationId, string machineId, DateTimeOffset now, DateTimeOffset afterReceivedAt,
        string afterDeliveryId, int limit, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<HookEventRecord>>(tx =>
        {
            return tx.Find<HookEventRecord>("MachineId", machineId)
                .Where(e => e.OrganizationId == organizationId && e.State == HookEventStates.Pending && e.ExpiresAt > now
                    && (e.ReceivedAt > afterReceivedAt || e.ReceivedAt == afterReceivedAt && string.CompareOrdinal(e.DeliveryId, afterDeliveryId) > 0))
                .OrderBy(e => e.ReceivedAt).ThenBy(e => e.DeliveryId, StringComparer.Ordinal).Take(Math.Clamp(limit, 1, 1000)).ToArray();
        }, cancellationToken);

    public ValueTask<bool> AnswerHookEventAsync(string organizationId, string machineId, string deliveryId, string state, string? message, DateTimeOffset at,
        CancellationToken cancellationToken = default)
        => Write<bool>(tx =>
        {
            if (tx.Get<HookEventRecord>(deliveryId) is not { State: HookEventStates.Pending } item
                || item.OrganizationId != organizationId || item.MachineId != machineId) return false;
            tx.Put(item with { State = state, Message = message, AnsweredAt = at, Headers = null, Body = null });
            return true;
        }, cancellationToken);

    public ValueTask<IReadOnlyList<HookEventRecord>> ListHookEventsAsync(string organizationId, string hookId, int limit, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<HookEventRecord>>(tx =>
        {
            return tx.Find<HookEventRecord>("HookId", hookId).Where(e => e.OrganizationId == organizationId)
                .OrderByDescending(e => e.ReceivedAt).ThenByDescending(e => e.DeliveryId, StringComparer.Ordinal)
                .Take(Math.Clamp(limit, 1, 1000)).Select(e => e with { Headers = null, Body = null }).ToArray();
        }, cancellationToken);

    public ValueTask<int> ExpireHookEventsAsync(DateTimeOffset now, DateTimeOffset forgetBefore, CancellationToken cancellationToken = default)
        => Write<int>(tx =>
        {
            var expired = 0;
            foreach (var item in tx.Find<HookEventRecord>())
            {
                if (item.State == HookEventStates.Pending)
                {
                    if (item.ExpiresAt > now) continue;
                    tx.Put(item with { State = HookEventStates.Expired, Message = "The machine did not take it in time.", Headers = null, Body = null });
                    expired++;
                }
                if (item.ReceivedAt < forgetBefore) tx.Delete(item);
            }
            return expired;
        }, cancellationToken);
}
