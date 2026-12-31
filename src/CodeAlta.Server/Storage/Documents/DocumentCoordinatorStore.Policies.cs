using CodeAlta.Fleet.Protocol;
using CodeAlta.Fleet.Protocol.Api;

namespace CodeAlta.Server.Storage.Documents;

internal sealed partial class DocumentCoordinatorStore
{
    public ValueTask<IReadOnlyList<PolicyDocumentRecord>> ListPolicyDocumentsAsync(string organizationId, long afterNumber, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<PolicyDocumentRecord>>(tx => tx.Org<PolicyDocumentRecord>(organizationId).Where(d => d.Number > Math.Max(0, afterNumber)).OrderBy(d => d.Number).ToArray(), cancellationToken);

    public ValueTask<bool> AppendPolicyDocumentAsync(PolicyDocumentRecord document, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<bool>(tx =>
        {
            if (tx.Org<PolicyDocumentRecord>(document.OrganizationId).Select(d => d.Number).DefaultIfEmpty().Max() != document.Number - 1) return false;
            tx.Put(document);
            tx.Audit(audit);
            return true;
        }, cancellationToken);
}
