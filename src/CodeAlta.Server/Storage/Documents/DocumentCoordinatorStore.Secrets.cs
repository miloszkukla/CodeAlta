using CodeAlta.Fleet.Protocol;
using CodeAlta.Fleet.Protocol.Api;

namespace CodeAlta.Server.Storage.Documents;

internal sealed partial class DocumentCoordinatorStore
{
    public ValueTask<IReadOnlyList<FleetSecretEntry>> ListFleetSecretsAsync(string organizationId, string ownerPersonId, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<FleetSecretEntry>>(tx =>
        {
            return tx.Find<FleetSecretRecord>("OwnerPersonId", ownerPersonId).Where(s => s.OrganizationId == organizationId)
                .OrderBy(s => s.Name.ToUpperInvariant(), StringComparer.Ordinal).ThenBy(s => s.ScopeKind, StringComparer.Ordinal).ThenBy(s => s.ScopeId, StringComparer.Ordinal)
                .Select(s => Entry(tx, s)).ToArray();
        }, cancellationToken);

    public ValueTask<FleetSecretEntry?> GetFleetSecretAsync(string organizationId, string id, CancellationToken cancellationToken = default)
        => Read<FleetSecretEntry?>(tx => tx.Get<FleetSecretRecord>(id) is { } secret && secret.OrganizationId == organizationId ? Entry(tx, secret) : null, cancellationToken);

    private static FleetSecretEntry Entry(CoordinatorTransaction tx, FleetSecretRecord secret)
        => new(secret, tx.Find<FleetSecretCopyRecord>("SecretId", secret.Id).Where(c => c.Version == secret.Version)
            .OrderBy(c => c.DeviceId, StringComparer.Ordinal).ToArray());

    public ValueTask<IReadOnlyList<FleetSecretEntry>> ListHeldFleetSecretsAsync(string organizationId, string deviceId, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<FleetSecretEntry>>(tx =>
        {
            var result = new List<FleetSecretEntry>();
            foreach (var copy in tx.Find<FleetSecretCopyRecord>("DeviceId", deviceId))
                if (tx.Get<FleetSecretRecord>(copy.SecretId) is { } secret && secret.OrganizationId == organizationId && secret.Version == copy.Version)
                    result.Add(new FleetSecretEntry(secret, [copy]));
            return result;
        }, cancellationToken);

    public ValueTask<FleetSecretPutOutcome> PutFleetSecretAsync(FleetSecretRecord secret, IReadOnlyList<FleetSecretCopyRecord> copies, AuditEntry audit,
        CancellationToken cancellationToken = default)
        => Write<FleetSecretPutOutcome>(tx =>
        {
            var held = tx.Get<FleetSecretRecord>(secret.Id);
            if (secret.Version == 1)
            {
                if (held is not null) return FleetSecretPutOutcome.Stale;
                if (tx.Find<FleetSecretRecord>("OwnerPersonId", secret.OwnerPersonId).Any(s => s.Kind == secret.Kind && s.ScopeKind == secret.ScopeKind
                    && s.ScopeId == secret.ScopeId && s.Name.ToUpperInvariant() == secret.Name.ToUpperInvariant())) return FleetSecretPutOutcome.NameTaken;
            }
            else
            {
                if (held is null || held.Version != secret.Version - 1 || held.OrganizationId != secret.OrganizationId || held.OwnerPersonId != secret.OwnerPersonId
                    || held.Kind != secret.Kind || held.ScopeKind != secret.ScopeKind || held.ScopeId != secret.ScopeId || held.Name.ToUpperInvariant() != secret.Name.ToUpperInvariant())
                    return FleetSecretPutOutcome.Stale;
                tx.Remove<FleetSecretCopyRecord>("SecretId", secret.Id);
            }
            tx.Put(secret with { CreatedAt = held?.CreatedAt ?? secret.SetAt });
            foreach (var copy in copies)
            {
                if (copy.SecretId != secret.Id || copy.Version != secret.Version) throw new InvalidOperationException("Mismatched fleet secret copy.");
                tx.Put(copy);
            }
            tx.Audit(audit);
            return FleetSecretPutOutcome.Written;
        }, cancellationToken);

    public ValueTask<IReadOnlyList<string>?> AddFleetSecretCopiesAsync(string organizationId, string id, int version, IReadOnlyList<FleetSecretCopyRecord> copies,
        AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<IReadOnlyList<string>?>(tx =>
        {
            if (tx.Get<FleetSecretRecord>(id) is not { } held || held.OrganizationId != organizationId || held.Version != version) return null;
            var added = new List<string>();
            foreach (var copy in copies)
            {
                if (copy.SecretId != id || copy.Version != version) throw new InvalidOperationException("Mismatched fleet secret copy.");
                if (tx.Get<FleetSecretCopyRecord>(id, copy.DeviceId) is not null) continue;
                tx.Put(copy);
                added.Add(copy.DeviceId);
            }
            if (added.Count > 0) tx.Audit(audit);
            return added;
        }, cancellationToken);

    public ValueTask<bool> RemoveFleetSecretCopyAsync(string organizationId, string id, string deviceId, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<bool>(tx =>
        {
            if (tx.Get<FleetSecretRecord>(id)?.OrganizationId != organizationId || tx.Get<FleetSecretCopyRecord>(id, deviceId) is not { } copy) return false;
            tx.Delete(copy);
            tx.Audit(audit);
            return true;
        }, cancellationToken);

    public ValueTask<bool> DeleteFleetSecretAsync(string organizationId, string id, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<bool>(tx =>
        {
            if (tx.Get<FleetSecretRecord>(id) is not { } secret || secret.OrganizationId != organizationId) return false;
            tx.Remove<FleetSecretCopyRecord>("SecretId", id);
            tx.Delete(secret);
            tx.Audit(audit);
            return true;
        }, cancellationToken);

    public ValueTask<bool> PutFleetEnvironmentAsync(FleetEnvironmentRecord environment, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<bool>(tx =>
        {
            if (tx.Find<FleetEnvironmentRecord>("OwnerPersonId", environment.OwnerPersonId).Any(e => e.Name == environment.Name && e.Id != environment.Id)) return false;
            if (tx.Get<FleetEnvironmentRecord>(environment.Id) is { } held && (held.OrganizationId != environment.OrganizationId
                || held.OwnerPersonId != environment.OwnerPersonId || held.Number >= environment.Number)) return false;
            tx.Put(environment);
            tx.Audit(audit);
            return true;
        }, cancellationToken);

    public ValueTask<IReadOnlyList<FleetEnvironmentRecord>> ListFleetEnvironmentsAsync(string organizationId, string? ownerPersonId, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<FleetEnvironmentRecord>>(tx =>
        {
            return tx.Org<FleetEnvironmentRecord>(organizationId).Where(e => ownerPersonId is null || e.OwnerPersonId == ownerPersonId)
                .OrderBy(e => e.Name, StringComparer.Ordinal).ToArray();
        }, cancellationToken);

    public ValueTask<FleetApprovalRecord> RequestFleetApprovalAsync(FleetApprovalRecord approval, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<FleetApprovalRecord>(tx =>
        {
            if (tx.Find<FleetApprovalRecord>("MachineId", approval.MachineId).FirstOrDefault(a => a.RunId == approval.RunId) is { } held) return held;
            if (tx.Get<FleetApprovalRecord>(approval.Id) is not null) throw new InvalidOperationException("Duplicate approval.");
            tx.Put(approval);
            tx.Audit(audit);
            return approval;
        }, cancellationToken);

    public ValueTask<FleetApprovalRecord?> GetFleetApprovalAsync(string organizationId, string id, CancellationToken cancellationToken = default)
        => Read<FleetApprovalRecord?>(tx => tx.Get<FleetApprovalRecord>(id) is { } approval && approval.OrganizationId == organizationId ? approval : null, cancellationToken);

    public ValueTask<IReadOnlyList<FleetApprovalRecord>> ListFleetApprovalsAsync(string organizationId, IReadOnlyCollection<string> environmentIds, int limit,
        CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<FleetApprovalRecord>>(tx =>
        {
            return tx.Org<FleetApprovalRecord>(organizationId).Where(a => environmentIds.Contains(a.EnvironmentId)).OrderByDescending(a => a.RequestedAt).Take(limit).ToArray();
        }, cancellationToken);

    public ValueTask<bool> ApproveFleetApprovalAsync(string organizationId, string id, string payload, string signature, string approverDeviceId, DateTimeOffset at,
        AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<bool>(tx =>
        {
            if (tx.Get<FleetApprovalRecord>(id) is not { Status: "pending" } held || held.OrganizationId != organizationId) return false;
            tx.Put(held with { Status = "approved", ApprovalPayload = payload, ApprovalSignature = signature, ApproverDeviceId = approverDeviceId, ApprovedAt = at });
            tx.Audit(audit);
            return true;
        }, cancellationToken);

    public ValueTask<int> RecordFleetSecretUsesAsync(IReadOnlyList<FleetSecretUseRecord> uses, CancellationToken cancellationToken = default)
        => Write<int>(tx =>
        {
            var added = 0;
            foreach (var use in uses)
            {
                if (tx.Get<FleetSecretUseRecord>(use.SecretId, use.MachineId, use.RunId, use.Version) is not null) continue;
                tx.Put(use);
                added++;
            }
            return added;
        }, cancellationToken);

    public ValueTask<IReadOnlyList<FleetSecretUseRecord>> ListFleetSecretUsesAsync(string organizationId, string secretId, int limit, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<FleetSecretUseRecord>>(tx =>
        {
            return tx.Find<FleetSecretUseRecord>("SecretId", secretId).Where(s => s.OrganizationId == organizationId)
                .OrderByDescending(s => s.UsedAt).ThenByDescending(s => s.ReceivedAt).Take(limit).ToArray();
        }, cancellationToken);
}
