using CodeAlta.Fleet.Protocol;
using CodeAlta.Fleet.Protocol.Api;

namespace CodeAlta.Server.Storage.Documents;

internal sealed partial class DocumentCoordinatorStore
{
    public ValueTask<bool> PutAutomationAsync(AutomationRecord automation, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<bool>(tx =>
        {
            var existing = tx.Get<AutomationRecord>(automation.OrganizationId, automation.AutomationId, automation.MachineId);
            if (existing?.Number >= automation.Number) return false;
            tx.Put(automation with { NextDue = existing?.NextDue });
            tx.Audit(audit);
            return true;
        }, cancellationToken);

    public ValueTask<AutomationRecord?> GetAutomationAsync(string organizationId, string automationId, string machineId, CancellationToken cancellationToken = default)
        => Read<AutomationRecord?>(tx => tx.Get<AutomationRecord>(organizationId, automationId, machineId), cancellationToken);

    public ValueTask<IReadOnlyList<AutomationRecord>> ListAutomationsAsync(string organizationId, string ownerPersonId, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<AutomationRecord>>(tx =>
        {
            return tx.Find<AutomationRecord>("OwnerPersonId", ownerPersonId).Where(a => a.OrganizationId == organizationId)
                .OrderBy(a => a.AutomationId, StringComparer.Ordinal).ThenBy(a => a.MachineId, StringComparer.Ordinal).ToArray();
        }, cancellationToken);

    public ValueTask<IReadOnlyList<(string AutomationId, string PersonId)>> ListAutomationHoldersAsync(string organizationId, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<(string AutomationId, string PersonId)>>(tx =>
        {
            return tx.Org<AutomationRecord>(organizationId).Where(a => !a.Removed).Select(a => (a.AutomationId, a.OwnerPersonId)).Distinct()
                .OrderBy(a => a.AutomationId, StringComparer.Ordinal).ThenBy(a => a.OwnerPersonId, StringComparer.Ordinal).ToArray();
        }, cancellationToken);

    public ValueTask<IReadOnlyList<AutomationRecord>> ListPendingAutomationsAsync(string organizationId, string machineId, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<AutomationRecord>>(tx =>
        {
            return tx.Find<AutomationRecord>("MachineId", machineId).Where(a => a.OrganizationId == organizationId && a.DeliveryState == AutomationDeliveryStates.Pending)
                .OrderBy(a => a.AutomationId, StringComparer.Ordinal).ToArray();
        }, cancellationToken);

    public ValueTask<bool> AcknowledgeAutomationAsync(string organizationId, string automationId, string machineId, long number, string state, string? message,
        CancellationToken cancellationToken = default)
        => Write<bool>(tx =>
        {
            if (tx.Get<AutomationRecord>(organizationId, automationId, machineId) is not { } held || held.Number != number) return false;
            tx.Put(held with { DeliveryState = state, DeliveryMessage = message });
            return true;
        }, cancellationToken);

    public ValueTask<bool> DeleteAutomationAsync(string organizationId, string automationId, string machineId, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<bool>(tx =>
        {
            if (tx.Get<AutomationRecord>(organizationId, automationId, machineId) is not { } automation) return false;
            tx.Delete(automation);
            tx.Audit(audit);
            return true;
        }, cancellationToken);

    public ValueTask<AutomationClaimOutcome> ClaimAutomationOccurrenceAsync(AutomationRunRecord claim, CancellationToken cancellationToken = default)
        => Write<AutomationClaimOutcome>(tx =>
        {
            ArgumentException.ThrowIfNullOrEmpty(claim.Occurrence);
            var held = tx.Find<AutomationRunRecord>("Occurrence", claim.Occurrence)
                .FirstOrDefault(run => run.OrganizationId == claim.OrganizationId && run.AutomationId == claim.AutomationId);
            if (held is not null)
            {
                if (held.RunId != claim.RunId || held.MachineId != claim.MachineId) return new(false, held);
                if (held.EndedAt is null) tx.Put(held with { LeaseUntil = claim.LeaseUntil, UpdatedAt = claim.UpdatedAt });
                return new(true, null);
            }
            if (DueTimeOf(claim.Occurrence) is { } due && tx.Get<ClaimFloor>(claim.OrganizationId, claim.AutomationId)?.Before >= due)
                return new(false, null);
            if (tx.Get<AutomationRunRecord>(claim.OrganizationId, claim.RunId) is { } known)
            {
                if (known.MachineId != claim.MachineId || known.AutomationId != claim.AutomationId) return new(false, known);
                tx.Put(known with { Occurrence = claim.Occurrence, LeaseUntil = claim.LeaseUntil, UpdatedAt = claim.UpdatedAt });
            }
            else tx.Put(claim);
            return new(true, null);
        }, cancellationToken);

    public ValueTask<int> RecordAutomationRunsAsync(IReadOnlyList<AutomationRunRecord> runs, int keep, DateTimeOffset claimsKeptAfter, CancellationToken cancellationToken = default)
        => Write<int>(tx =>
        {
            var written = 0;
            var touched = new HashSet<(string Organization, string Automation)>();
            foreach (var run in runs)
            {
                if (tx.Get<AutomationRunRecord>(run.OrganizationId, run.RunId) is { } known)
                {
                    if (known.MachineId != run.MachineId || known.AutomationId != run.AutomationId) continue;
                    tx.Put(run with { Occurrence = known.Occurrence, LeaseUntil = run.LeaseUntil ?? known.LeaseUntil, ActingAs = run.ActingAs ?? known.ActingAs });
                }
                else tx.Put(run);
                touched.Add((run.OrganizationId, run.AutomationId));
                written++;
            }
            foreach (var (org, automation) in touched)
            {
                var floor = tx.Get<ClaimFloor>(org, automation);
                foreach (var old in Runs(tx, org, automation).Skip(keep))
                {
                    if (old.Occurrence is not null)
                    {
                        if (old.StartedAt >= claimsKeptAfter) continue;
                        if (floor is null || old.StartedAt > floor.Before)
                        {
                            floor = new ClaimFloor(org, automation, old.StartedAt);
                            tx.Put(floor);
                        }
                    }
                    tx.Delete(old);
                }
            }
            return written;
        }, cancellationToken);

    public ValueTask SetAutomationNextDueAsync(string organizationId, string machineId, IReadOnlyList<(string AutomationId, DateTimeOffset? NextDue)> schedules,
        CancellationToken cancellationToken = default)
        => Write(tx =>
        {
            foreach (var (id, due) in schedules)
                if (tx.Get<AutomationRecord>(organizationId, id, machineId) is { } record) tx.Put(record with { NextDue = due });
        }, cancellationToken);

    public ValueTask<IReadOnlyList<AutomationRunRecord>> ListAutomationRunsAsync(string organizationId, string automationId, int limit, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<AutomationRunRecord>>(tx => Runs(tx, organizationId, automationId).Take(limit).ToArray(), cancellationToken);

    private static IEnumerable<AutomationRunRecord> Runs(CoordinatorTransaction tx, string organizationId, string automationId)
        => tx.Find<AutomationRunRecord>("AutomationId", automationId).Where(r => r.OrganizationId == organizationId)
            .OrderByDescending(r => r.StartedAt).ThenByDescending(r => r.RunId, StringComparer.Ordinal);

    private static DateTimeOffset? DueTimeOf(string occurrence)
    {
        if (occurrence.StartsWith("event:", StringComparison.Ordinal)) return null;
        var at = occurrence.LastIndexOf('@');
        return at >= 0 && DateTimeOffset.TryParseExact(occurrence[(at + 1)..], "yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var due) ? due : null;
    }
}
