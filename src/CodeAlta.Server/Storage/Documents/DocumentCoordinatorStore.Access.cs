using CodeAlta.Fleet.Protocol;
using CodeAlta.Fleet.Protocol.Api;

namespace CodeAlta.Server.Storage.Documents;

internal sealed partial class DocumentCoordinatorStore
{
    public ValueTask<AccessSnapshot> ReadAccessAsync(string organizationId, CancellationToken cancellationToken = default)
        => Read<AccessSnapshot>(tx =>
        {
            var teams = tx.Org<TeamRecord>(organizationId).OrderBy(t => t.Name, StringComparer.Ordinal).ThenBy(t => t.Id, StringComparer.Ordinal).ToArray();
            var ids = teams.Select(team => team.Id).ToHashSet();
            return new AccessSnapshot(
                tx.Org<PersonRecord>(organizationId).OrderBy(p => p.CreatedAt).ThenBy(p => p.Id, StringComparer.Ordinal).ToArray(), teams,
                tx.Find<TeamMemberRecord>().Where(m => ids.Contains(m.TeamId)).OrderBy(m => m.TeamId, StringComparer.Ordinal).ThenBy(m => m.AddedAt).ToArray(),
                tx.Org<GrantRecord>(organizationId).Where(g => g.Status != FleetGrantStatuses.Revoked).OrderBy(g => g.CreatedAt).ThenBy(g => g.Id, StringComparer.Ordinal).ToArray(),
                tx.Org<ServiceIdentityRecord>(organizationId).OrderBy(s => s.Name, StringComparer.Ordinal).ThenBy(s => s.Id, StringComparer.Ordinal).ToArray(),
                tx.Org<ResourceOwnerRecord>(organizationId).ToArray());
        }, cancellationToken);

    private static bool NameTaken(CoordinatorTransaction tx, PersonRecord person, string name)
        => tx.Org<PersonRecord>(person.OrganizationId).Any(p => p.Id != person.Id && p.IsActive && string.Equals(p.DisplayName, name, StringComparison.OrdinalIgnoreCase));

    private static bool LastOwner(CoordinatorTransaction tx, PersonRecord person)
        => person is { Role: PersonRoles.Owner, IsActive: true }
            && !tx.Org<PersonRecord>(person.OrganizationId).Any(p => p.Id != person.Id && p.IsActive && p.Role == PersonRoles.Owner);

    private static Dictionary<string, DateTimeOffset?> Invitations(CoordinatorTransaction tx, string organizationId)
    {
        var eligible = tx.Org<PersonRecord>(organizationId).Where(p => p.IsActive).Select(p => p.Id).ToHashSet();
        foreach (var device in tx.Org<DeviceRecord>(organizationId))
            if (device.OwnerPersonId is { } id && (device.Status != DeviceStatuses.Revoked || device.ApprovedAt is not null)) eligible.Remove(id);
        return tx.Org<EnrollmentTokenRecord>(organizationId)
            .Where(t => t.Label == EnrollmentTokenRecord.InvitationLabel && t.OwnerPersonId is { } id && eligible.Contains(id))
            .GroupBy(t => t.OwnerPersonId!).Select(g => g.OrderByDescending(t => t.CreatedAt).ThenBy(t => t.UsedAt is not null).First())
            .ToDictionary(t => t.OwnerPersonId!, t => t.UsedAt is null ? t.ExpiresAt : (DateTimeOffset?)null, StringComparer.Ordinal);
    }

    public ValueTask<bool> AddPersonAsync(PersonRecord person, EnrollmentTokenRecord invitation, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<bool>(tx =>
        {
            if (tx.Get<PersonRecord>(person.Id) is not null || NameTaken(tx, person, person.DisplayName)) return false;
            tx.Put(person);
            AddToken(tx, invitation);
            tx.Audit(audit);
            return true;
        }, cancellationToken);

    public ValueTask<IReadOnlyDictionary<string, DateTimeOffset?>> ListReplaceableInvitationsAsync(string organizationId, CancellationToken cancellationToken = default)
        => Read<IReadOnlyDictionary<string, DateTimeOffset?>>(tx => Invitations(tx, organizationId), cancellationToken);

    public ValueTask<bool> ReplaceInvitationAsync(PersonRecord person, EnrollmentTokenRecord invitation, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<bool>(tx =>
        {
            if (person.Id != invitation.OwnerPersonId || person.OrganizationId != invitation.OrganizationId || tx.Get<PersonRecord>(person.Id) != person
                || !Invitations(tx, person.OrganizationId).ContainsKey(person.Id)) return false;
            foreach (var token in tx.Find<EnrollmentTokenRecord>("OwnerPersonId", person.Id))
                if (token.OrganizationId == person.OrganizationId && token.UsedAt is null && token.Label == EnrollmentTokenRecord.InvitationLabel) tx.Delete(token);
            AddToken(tx, invitation);
            tx.Audit(audit);
            return true;
        }, cancellationToken);

    private static bool PersonReferenced(CoordinatorTransaction tx, PersonRecord person)
    {
        bool Any<T>(string field) where T : class => tx.Find<T>(field, person.Id).Any();
        var quoted = $"\"{person.Id}\"";
        var org = person.OrganizationId;
        return Any<DeviceRecord>("OwnerPersonId") || Any<MetadataKeyRecord>("PersonId") || Any<RecoveryKeyRecord>("PersonId")
            || Any<LoginRecord>("PersonId") || Any<PasskeyRecord>("PersonId") || Any<FleetSecretRecord>("OwnerPersonId")
            || Any<FleetSecretRecord>("SetByPersonId") || Any<FleetEnvironmentRecord>("OwnerPersonId") || Any<AutomationRecord>("OwnerPersonId")
            || Any<BudgetRecord>("OwnerPersonId") || Any<HookRecord>("OwnerPersonId") || Any<SessionRecord>("PersonId")
            || Any<TeamRecord>("CreatedByPersonId") || Any<TeamMemberRecord>("PersonId") || Any<ServiceIdentityRecord>("OwnerId")
            || Any<ServiceIdentityRecord>("CreatedByPersonId") || Any<GrantRecord>("SubjectId") || Any<GrantRecord>("CreatedByPersonId")
            || Any<ResourceOwnerRecord>("OwnerId") || Any<ResourceOwnerRecord>("AuthorPersonId") || Any<TransferRecord>("FromId")
            || Any<TransferRecord>("ToId") || Any<TransferRecord>("OfferedByPersonId") || Any<TransferRecord>("DecidedByPersonId")
            || Any<AccessProposalRecord>("PersonId") || Any<AccessProposalRecord>("DecidedByPersonId") || Any<OnCallRotationRecord>("UpdatedByPersonId")
            || Any<ScopeProviderRecord>("OwnerId") || Any<ScopeProviderRecord>("UpdatedByPersonId")
            || tx.Org<AccessDocumentRecord>(org).Any(d => d.Payload.Contains(quoted, StringComparison.Ordinal))
            || tx.Org<FleetEnvironmentRecord>(org).Any(e => e.Payload.Contains(quoted, StringComparison.Ordinal))
            || tx.Org<OnCallRotationRecord>(org).Any(r => r.People.Contains(person.Id))
            || tx.Org<AccessProposalRecord>(org).Any(p => p.Payload.Contains(quoted, StringComparison.Ordinal));
    }

    public ValueTask<bool> DeletePersonAsync(PersonRecord person, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<bool>(tx =>
        {
            if (tx.Get<PersonRecord>(person.Id) != person || PersonReferenced(tx, person)) return false;
            tx.Remove<EnrollmentTokenRecord>("OwnerPersonId", person.Id);
            tx.Remove<NotificationRecord>("PersonId", person.Id);
            tx.Delete(person);
            tx.Audit(audit);
            return true;
        }, cancellationToken);

    public ValueTask<bool> RenamePersonAsync(PersonRecord person, string displayName, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<bool>(tx =>
        {
            if (tx.Get<PersonRecord>(person.Id) != person || NameTaken(tx, person, displayName)) return false;
            tx.Put(person with { DisplayName = displayName });
            tx.Audit(audit);
            return true;
        }, cancellationToken);

    public ValueTask<RoleChangeOutcome> SetPersonRoleAsync(string organizationId, string personId, string role, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<RoleChangeOutcome>(tx =>
        {
            if (tx.Get<PersonRecord>(personId) is not { } person || person.OrganizationId != organizationId) return RoleChangeOutcome.NotFound;
            if (role != PersonRoles.Owner && LastOwner(tx, person)) return RoleChangeOutcome.LastOwner;
            tx.Put(person with { Role = role });
            tx.Audit(audit);
            return RoleChangeOutcome.Changed;
        }, cancellationToken);

    public ValueTask<bool> ApplyGroupRoleAsync(PersonRecord person, string role, AuditEntry audit, CancellationToken cancellationToken)
        => Write<bool>(tx =>
        {
            if (!person.IsActive || person.Role == PersonRoles.Owner || role == PersonRoles.Owner || role == person.Role
                || tx.Get<PersonRecord>(person.Id) is not { IsActive: true } held || held.OrganizationId != person.OrganizationId || held.Role != person.Role) return false;
            tx.Put(held with { Role = role });
            tx.Audit(audit);
            return true;
        }, cancellationToken);

    public ValueTask<RoleChangeOutcome> SuspendPersonAsync(string organizationId, string personId, DateTimeOffset now, IReadOnlyList<TransferRecord> transfers,
        IReadOnlyList<ResourceOwnerRecord> owners, IReadOnlyList<AuditEntry> audit, CancellationToken cancellationToken = default)
        => Write<RoleChangeOutcome>(tx =>
        {
            if (tx.Get<PersonRecord>(personId) is not { } person || person.OrganizationId != organizationId) return RoleChangeOutcome.NotFound;
            if (LastOwner(tx, person)) return RoleChangeOutcome.LastOwner;
            tx.Put(person with { Status = FleetPersonStatuses.Suspended, SuspendedAt = now });
            foreach (var token in tx.Find<EnrollmentTokenRecord>("OwnerPersonId", personId))
                if (token.OrganizationId == organizationId && token.UsedAt is null) tx.Delete(token);
            foreach (var member in tx.Find<TeamMemberRecord>("PersonId", personId))
            {
                if (tx.Get<TeamRecord>(member.TeamId) is { } team) tx.Put(team with { Version = team.Version + 1 });
                tx.Delete(member);
            }
            foreach (var device in tx.Find<DeviceRecord>("OwnerPersonId", personId)) tx.Remove<GrantWrap>("DeviceId", device.Id);
            foreach (var grant in tx.Find<GrantRecord>("SubjectId", personId))
            {
                if (grant.OrganizationId != organizationId || grant.SubjectKind != FleetPrincipalKinds.Person) continue;
                tx.Remove<GrantWrap>("GrantId", grant.Id);
                if (grant.Status != FleetGrantStatuses.Revoked) tx.Put(grant with { Status = FleetGrantStatuses.Revoked, RevokedAt = now });
            }
            foreach (var item in tx.Org<TransferRecord>(organizationId))
            {
                if (item.State == FleetTransferStates.Offered && (item.FromKind == FleetPrincipalKinds.Person && item.FromId == personId
                    || item.ToKind == FleetPrincipalKinds.Person && item.ToId == personId))
                    tx.Put(item with { State = FleetTransferStates.Cancelled, DecidedAt = now });
            }
            foreach (var transfer in transfers) tx.Put(transfer);
            foreach (var owner in owners) UpsertOwner(tx, owner);
            foreach (var entry in audit) tx.Audit(entry);
            return RoleChangeOutcome.Changed;
        }, cancellationToken);

    public ValueTask<bool> PutTeamAsync(TeamRecord team, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<bool>(tx =>
        {
            var held = tx.Get<TeamRecord>(team.Id);
            if (held is null ? team.Version != 1 : held.OrganizationId != team.OrganizationId || held.Version != team.Version - 1) return false;
            tx.Put(held is null ? team : team with { CreatedAt = held.CreatedAt, CreatedByPersonId = held.CreatedByPersonId });
            if (team.DissolvedAt is not null) tx.Remove<TeamMemberRecord>("TeamId", team.Id);
            tx.Audit(audit);
            return true;
        }, cancellationToken);

    public ValueTask<bool> SetTeamMemberAsync(string teamId, string personId, string? role, DateTimeOffset now, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<bool>(tx =>
        {
            var held = tx.Get<TeamMemberRecord>(teamId, personId);
            if (held?.Role == role || tx.Get<TeamRecord>(teamId) is not { } team) return false;
            if (role is null) tx.Delete(held!);
            else tx.Put(new TeamMemberRecord(teamId, personId, role, held?.AddedAt ?? now));
            tx.Put(team with { Version = team.Version + 1 });
            tx.Audit(audit);
            return true;
        }, cancellationToken);

    public ValueTask PutServiceIdentityAsync(ServiceIdentityRecord identity, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write(tx =>
        {
            var existing = tx.Get<ServiceIdentityRecord>(identity.Id);
            tx.Put(existing is null ? identity : existing with { Name = identity.Name, Enabled = identity.Enabled });
            tx.Audit(audit);
        }, cancellationToken);

    public ValueTask AddGrantAsync(GrantRecord grant, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write(tx =>
        {
            if (tx.Get<GrantRecord>(grant.Id) is not null) throw new InvalidOperationException("Duplicate grant.");
            tx.Put(grant with { RevokedAt = null });
            tx.Audit(audit);
        }, cancellationToken);

    public ValueTask<GrantRecord?> SetGrantStatusAsync(string grantId, string expected, string status, DateTimeOffset at, AuditEntry audit,
        CancellationToken cancellationToken = default)
        => Write<GrantRecord?>(tx =>
        {
            if (tx.Get<GrantRecord>(grantId) is not { } held || held.Status != expected) return null;
            var changed = held with { Status = status, RevokedAt = status == FleetGrantStatuses.Revoked ? at : null };
            tx.Put(changed);
            if (status == FleetGrantStatuses.Revoked) tx.Remove<GrantWrap>("GrantId", grantId);
            tx.Audit(audit);
            return changed;
        }, cancellationToken);

    public ValueTask<IReadOnlyList<(ScopeProviderRecord Provider, IReadOnlyList<string> Machines)>> ListScopeProvidersAsync(string organizationId,
        CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<(ScopeProviderRecord Provider, IReadOnlyList<string> Machines)>>(tx =>
        {
            var keys = tx.Find<ProviderWrap>().ToLookup(k => k.ProviderId, k => k.DeviceId);
            return tx.Org<ScopeProviderRecord>(organizationId).OrderBy(p => p.Name, StringComparer.Ordinal).ThenBy(p => p.Id, StringComparer.Ordinal)
                .Select(p => (p, (IReadOnlyList<string>)keys[p.Id].Order(StringComparer.Ordinal).ToArray())).ToArray();
        }, cancellationToken);

    public ValueTask<bool> PutScopeProviderAsync(ScopeProviderRecord provider, IReadOnlyList<(string DeviceId, string Wrapped)> wraps, AuditEntry audit,
        CancellationToken cancellationToken = default)
        => Write<bool>(tx =>
        {
            if (tx.Get<ScopeProviderRecord>(provider.Id) is { } held && (held.OrganizationId != provider.OrganizationId || held.OwnerKind != provider.OwnerKind
                || held.OwnerId != provider.OwnerId || held.Version >= provider.Version)) return false;
            tx.Put(provider);
            tx.Remove<ProviderWrap>("ProviderId", provider.Id);
            foreach (var (deviceId, wrapped) in wraps) tx.Put(new ProviderWrap(provider.Id, deviceId, wrapped));
            tx.Audit(audit);
            return true;
        }, cancellationToken);

    public ValueTask<bool> DeleteScopeProviderAsync(string organizationId, string providerId, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<bool>(tx =>
        {
            if (tx.Get<ScopeProviderRecord>(providerId) is not { } provider || provider.OrganizationId != organizationId) return false;
            tx.Remove<ProviderWrap>("ProviderId", providerId);
            tx.Delete(provider);
            tx.Audit(audit);
            return true;
        }, cancellationToken);

    public ValueTask<IReadOnlyList<(ScopeProviderRecord Provider, string Wrapped)>> ListScopeProviderKeysAsync(string deviceId, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<(ScopeProviderRecord Provider, string Wrapped)>>(tx =>
        {
            var result = new List<(ScopeProviderRecord, string)>();
            foreach (var key in tx.Find<ProviderWrap>("DeviceId", deviceId).OrderBy(k => k.ProviderId, StringComparer.Ordinal))
                if (tx.Get<ScopeProviderRecord>(key.ProviderId) is { } provider) result.Add((provider, key.Wrapped));
            return result;
        }, cancellationToken);

    public ValueTask<IReadOnlyList<(string GrantId, string DeviceId)>> ListGrantKeyDevicesAsync(string organizationId, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<(string GrantId, string DeviceId)>>(tx =>
        {
            var grants = tx.Org<GrantRecord>(organizationId).Select(g => g.Id).ToHashSet();
            return tx.Find<GrantWrap>().Where(k => grants.Contains(k.GrantId)).OrderBy(k => k.GrantId, StringComparer.Ordinal)
                .ThenBy(k => k.DeviceId, StringComparer.Ordinal).Select(k => (k.GrantId, k.DeviceId)).ToArray();
        }, cancellationToken);

    public ValueTask<GrantRecord?> ActivateGrantKeysAsync(string grantId, string sealedText, IReadOnlyList<(string DeviceId, string Wrapped)> wraps, DateTimeOffset at,
        AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<GrantRecord?>(tx =>
        {
            if (tx.Get<GrantRecord>(grantId) is not { Status: FleetGrantStatuses.PendingKeys or FleetGrantStatuses.Active } held) return null;
            var changed = held with { Status = FleetGrantStatuses.Active };
            tx.Put(changed);
            tx.Remove<GrantWrap>("GrantId", grantId);
            foreach (var (deviceId, wrapped) in wraps) tx.Put(new GrantWrap(grantId, deviceId, sealedText, wrapped));
            tx.Audit(audit);
            return changed;
        }, cancellationToken);

    public ValueTask<IReadOnlyList<(string GrantId, string? ScopeId, string Sealed, string Wrapped)>> ListGrantKeysAsync(string deviceId,
        CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<(string GrantId, string? ScopeId, string Sealed, string Wrapped)>>(tx =>
        {
            var result = new List<(string, string?, string, string)>();
            foreach (var key in tx.Find<GrantWrap>("DeviceId", deviceId))
                if (tx.Get<GrantRecord>(key.GrantId) is { Status: FleetGrantStatuses.Active } grant)
                    result.Add((key.GrantId, grant.ScopeId, key.Sealed, key.Wrapped));
            return result;
        }, cancellationToken);

    private static void UpsertOwner(CoordinatorTransaction tx, ResourceOwnerRecord owner)
    {
        var held = tx.Get<ResourceOwnerRecord>(owner.OrganizationId, owner.ResourceKind, owner.ResourceId);
        tx.Put(owner with { AuthorPersonId = held?.AuthorPersonId ?? owner.AuthorPersonId, AuthorSessionId = held?.AuthorSessionId ?? owner.AuthorSessionId });
    }

    public ValueTask PutResourceOwnerAsync(ResourceOwnerRecord owner, AuditEntry? audit, CancellationToken cancellationToken = default)
        => Write(tx =>
        {
            UpsertOwner(tx, owner);
            tx.Audit(audit);
        }, cancellationToken);

    public ValueTask<bool> OfferTransferAsync(TransferRecord transfer, AuditEntry audit, CancellationToken cancellationToken = default)
        => OfferTransferAsync(transfer, null, [], audit, cancellationToken);

    public ValueTask<(string Sealed, string Wrapped)?> GetTransferHandoverAsync(string transferId, string deviceId, CancellationToken cancellationToken = default)
        => Read<(string Sealed, string Wrapped)?>(tx => tx.Get<TransferWrap>(transferId, deviceId) is { } key ? (key.Sealed, key.Wrapped) : null, cancellationToken);

    public ValueTask<bool> OfferTransferAsync(TransferRecord transfer, string? sealedText, IReadOnlyList<(string DeviceId, string Wrapped)> wraps, AuditEntry audit,
        CancellationToken cancellationToken = default)
        => Write<bool>(tx =>
        {
            if (tx.Get<TransferRecord>(transfer.Id) is not null || tx.Find<TransferRecord>("ResourceId", transfer.ResourceId).Any(t =>
                t.OrganizationId == transfer.OrganizationId && t.ResourceKind == transfer.ResourceKind && t.State == FleetTransferStates.Offered)) return false;
            tx.Put(transfer with { HasHandover = sealedText is not null && wraps.Count != 0 });
            if (sealedText is not null)
                foreach (var (deviceId, wrapped) in wraps) tx.Put(new TransferWrap(transfer.Id, deviceId, sealedText, wrapped));
            tx.Audit(audit);
            return true;
        }, cancellationToken);

    public ValueTask<TransferRecord?> DecideTransferAsync(string transferId, string state, string personId, DateTimeOffset at, ResourceOwnerRecord? owner, AuditEntry audit,
        CancellationToken cancellationToken = default)
        => Write<TransferRecord?>(tx =>
        {
            if (tx.Get<TransferRecord>(transferId) is not { State: FleetTransferStates.Offered } held) return null;
            var changed = held with { State = state, DecidedByPersonId = personId, DecidedAt = at, HasHandover = state == FleetTransferStates.Accepted && held.HasHandover };
            tx.Put(changed);
            if (state != FleetTransferStates.Accepted) tx.Remove<TransferWrap>("TransferId", transferId);
            if (owner is not null) UpsertOwner(tx, owner);
            tx.Audit(audit);
            return changed;
        }, cancellationToken);

    public ValueTask<TransferRecord?> GetTransferAsync(string transferId, CancellationToken cancellationToken = default)
        => Read<TransferRecord?>(tx => tx.Get<TransferRecord>(transferId), cancellationToken);

    public ValueTask<IReadOnlyList<TransferRecord>> ListTransfersAsync(string organizationId, int limit, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<TransferRecord>>(tx =>
        {
            return tx.Org<TransferRecord>(organizationId).OrderByDescending(t => t.OfferedAt).ThenBy(t => t.Id, StringComparer.Ordinal).Take(Math.Max(1, limit)).ToArray();
        }, cancellationToken);

    public ValueTask<IReadOnlyList<AccessDocumentRecord>> ListAccessDocumentsAsync(string organizationId, long afterNumber, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<AccessDocumentRecord>>(tx => tx.Org<AccessDocumentRecord>(organizationId).Where(d => d.Number > Math.Max(0, afterNumber)).OrderBy(d => d.Number).ToArray(), cancellationToken);

    public ValueTask<bool> AppendAccessDocumentAsync(AccessDocumentRecord document, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<bool>(tx =>
        {
            if (tx.Org<AccessDocumentRecord>(document.OrganizationId).Select(d => d.Number).DefaultIfEmpty().Max() != document.Number - 1) return false;
            tx.Put(document);
            tx.Audit(audit);
            return true;
        }, cancellationToken);

    public ValueTask AddProposalAsync(AccessProposalRecord proposal, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write(tx =>
        {
            if (tx.Get<AccessProposalRecord>(proposal.Id) is not null) throw new InvalidOperationException("Duplicate proposal.");
            tx.Put(proposal with { DecidedByPersonId = null, DecidedAt = null });
            tx.Audit(audit);
        }, cancellationToken);

    public ValueTask<IReadOnlyList<AccessProposalRecord>> ListProposalsAsync(string organizationId, int limit, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<AccessProposalRecord>>(tx => tx.Org<AccessProposalRecord>(organizationId).OrderByDescending(p => p.CreatedAt).ThenBy(p => p.Id, StringComparer.Ordinal).Take(Math.Max(1, limit)).ToArray(), cancellationToken);

    public ValueTask<AccessProposalRecord?> DecideProposalAsync(string proposalId, string state, string personId, DateTimeOffset at, AuditEntry audit,
        CancellationToken cancellationToken = default)
        => Write<AccessProposalRecord?>(tx =>
        {
            if (tx.Get<AccessProposalRecord>(proposalId) is not { State: FleetAccessProposalStates.Open } held) return null;
            var changed = held with { State = state, DecidedByPersonId = personId, DecidedAt = at };
            tx.Put(changed);
            tx.Audit(audit);
            return changed;
        }, cancellationToken);
}
