using CodeAlta.Fleet.Protocol;
using CodeAlta.Fleet.Protocol.Api;

namespace CodeAlta.Server.Storage.Documents;

internal sealed partial class DocumentCoordinatorStore
{
    public ValueTask<OnCallRotationRecord?> GetOnCallRotationAsync(string organizationId, string teamId, CancellationToken cancellationToken = default)
        => Read<OnCallRotationRecord?>(tx => tx.Get<OnCallRotationRecord>(organizationId, teamId), cancellationToken);

    public ValueTask<IReadOnlyList<OnCallRotationRecord>> ListOnCallRotationsAsync(string organizationId, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<OnCallRotationRecord>>(tx => tx.Org<OnCallRotationRecord>(organizationId).OrderBy(r => r.TeamId, StringComparer.Ordinal).ToArray(), cancellationToken);

    public ValueTask PutOnCallRotationAsync(OnCallRotationRecord rotation, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write(tx =>
        {
            tx.Put(rotation);
            tx.Audit(audit);
        }, cancellationToken);

    public ValueTask<bool> DeleteOnCallRotationAsync(string organizationId, string teamId, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<bool>(tx =>
        {
            if (tx.Get<OnCallRotationRecord>(organizationId, teamId) is not { } rotation) return false;
            tx.Delete(rotation);
            tx.Audit(audit);
            return true;
        }, cancellationToken);
}
