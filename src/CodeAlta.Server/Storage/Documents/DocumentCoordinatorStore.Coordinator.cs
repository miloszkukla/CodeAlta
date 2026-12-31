using CodeAlta.Fleet.Protocol;
using CodeAlta.Fleet.Protocol.Api;

namespace CodeAlta.Server.Storage.Documents;

internal sealed partial class DocumentCoordinatorStore
{
    public ValueTask<int> GetSchemaVersionAsync(CancellationToken cancellationToken = default)
        => Read<int>(tx => tx.Head.Format, cancellationToken);

    public ValueTask<OrganizationRecord?> GetOrganizationAsync(CancellationToken cancellationToken = default)
        => Read<OrganizationRecord?>(tx =>
        {
            var organization = tx.Get<OrganizationRecord>();
            if (organization?.Id != tx.Head.OrganizationId)
            {
                tx.CheckVersion();
                throw new InvalidDataException("Missing or inconsistent coordinator organization.");
            }
            return organization;
        }, cancellationToken);

    public ValueTask<bool> CreateOrganizationAsync(OrganizationRecord organization, PersonRecord owner, DeviceRecord device, DeviceListEntryRecord firstEntry,
        AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<bool>(tx =>
        {
            if (tx.Head.OrganizationId is not null || tx.Get<OrganizationRecord>() is not null) return false;
            tx.Put(organization);
            tx.Put(owner);
            tx.Put(device);
            tx.Put(firstEntry);
            tx.Audit(audit);
            return true;
        }, cancellationToken);

    public ValueTask<PersonRecord?> GetPersonAsync(string personId, CancellationToken cancellationToken = default)
        => Read<PersonRecord?>(tx => tx.Get<PersonRecord>(personId), cancellationToken);

    public ValueTask<IReadOnlyList<PersonRecord>> ListPeopleAsync(string organizationId, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<PersonRecord>>(tx => tx.Org<PersonRecord>(organizationId).OrderBy(p => p.CreatedAt).ThenBy(p => p.Id, StringComparer.Ordinal).ToArray(), cancellationToken);

    public ValueTask<DeviceRecord?> GetDeviceAsync(string deviceId, CancellationToken cancellationToken = default)
        => Read<DeviceRecord?>(tx => tx.Get<DeviceRecord>(deviceId), cancellationToken);

    public ValueTask<(DeviceRecord? Device, bool PersonSuspended)> GetDeviceOfRequestAsync(string deviceId, CancellationToken cancellationToken = default)
        => Read<(DeviceRecord? Device, bool PersonSuspended)>(tx =>
        {
            var device = tx.Get<DeviceRecord>(deviceId);
            return (device, device?.OwnerPersonId is { } id && tx.Get<PersonRecord>(id) is { IsActive: false });
        }, cancellationToken);

    public ValueTask<IReadOnlyList<DeviceRecord>> ListDevicesAsync(string organizationId, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<DeviceRecord>>(tx => tx.Org<DeviceRecord>(organizationId).OrderBy(d => d.CreatedAt).ThenBy(d => d.Id, StringComparer.Ordinal).ToArray(), cancellationToken);

    public ValueTask<IReadOnlyList<DeviceListEntryRecord>> ListDeviceListAsync(string organizationId, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<DeviceListEntryRecord>>(tx => tx.Org<DeviceListEntryRecord>(organizationId).OrderBy(x => x.Sequence).ToArray(), cancellationToken);

    public ValueTask<DeviceListEntryRecord?> GetLastDeviceListEntryAsync(string organizationId, CancellationToken cancellationToken = default)
        => Read<DeviceListEntryRecord?>(tx => LastDeviceEntry(tx, organizationId), cancellationToken);

    private static DeviceListEntryRecord? LastDeviceEntry(CoordinatorTransaction tx, string organizationId)
        => tx.Org<DeviceListEntryRecord>(organizationId).MaxBy(x => x.Sequence);

    private static bool CanAppend(CoordinatorTransaction tx, DeviceListEntryRecord entry)
        => LastDeviceEntry(tx, entry.OrganizationId) is { } last && entry.Sequence == last.Sequence + 1;

    private static bool HasFingerprint(CoordinatorTransaction tx, DeviceRecord device)
        => tx.Find<DeviceRecord>("Fingerprint", device.Fingerprint).Any();

    private static void AddToken(CoordinatorTransaction tx, EnrollmentTokenRecord token)
    {
        if (tx.Get<EnrollmentTokenRecord>(token.TokenHash) is not null) throw new InvalidOperationException("Duplicate enrollment token.");
        tx.Put(token with { UsedAt = null, UsedByDeviceId = null });
    }

    public ValueTask CreateEnrollmentTokenAsync(EnrollmentTokenRecord token, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write(tx =>
        {
            AddToken(tx, token);
            tx.Audit(audit);
        }, cancellationToken);

    public ValueTask<(EnrollmentOutcome Outcome, DeviceRecord? Device)> EnrollDeviceAsync(string tokenHash, DeviceRecord device, DateTimeOffset now, AuditEntry audit,
        CancellationToken cancellationToken = default)
        => Write<(EnrollmentOutcome Outcome, DeviceRecord? Device)>(tx =>
        {
            var token = tx.Get<EnrollmentTokenRecord>(tokenHash);
            if (token is null) return (EnrollmentOutcome.TokenUnknown, null);
            if (token.UsedAt is not null) return (EnrollmentOutcome.TokenUsed, null);
            if (token.ExpiresAt <= now) return (EnrollmentOutcome.TokenExpired, null);
            if (tx.Get<DeviceRecord>(device.Id) is not null || HasFingerprint(tx, device)) return (EnrollmentOutcome.DeviceExists, null);
            var registered = device with
            {
                OrganizationId = token.OrganizationId, OwnerPersonId = token.OwnerPersonId, Status = DeviceStatuses.Pending,
                EnrolledByDeviceId = token.CreatedByDeviceId, EnrollmentTokenId = token.Id, CreatedAt = now, ApprovedAt = null, RevokedAt = null, Version = 1,
            };
            tx.Put(token with { UsedAt = now, UsedByDeviceId = device.Id });
            tx.Put(registered);
            tx.Audit(audit);
            return (EnrollmentOutcome.Enrolled, registered);
        }, cancellationToken);

    public ValueTask<(DeviceListAppendOutcome Outcome, DeviceRecord? Device)> AppendDeviceListEntryAsync(DeviceListEntryRecord entry, string expectedStatus, string newStatus,
        string? ownerPersonId, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<(DeviceListAppendOutcome Outcome, DeviceRecord? Device)>(tx =>
        {
            if (!CanAppend(tx, entry)) return (DeviceListAppendOutcome.Conflict, null);
            var device = tx.Get<DeviceRecord>(entry.DeviceId);
            if (device is null || device.Status != expectedStatus) return (DeviceListAppendOutcome.DeviceStateChanged, device);
            var changed = device with
            {
                Status = newStatus, OwnerPersonId = ownerPersonId ?? device.OwnerPersonId, Version = device.Version + 1,
                ApprovedAt = newStatus == DeviceStatuses.Approved ? entry.RecordedAt : device.ApprovedAt,
                RevokedAt = newStatus == DeviceStatuses.Revoked ? entry.RecordedAt : device.RevokedAt,
            };
            tx.Put(changed);
            tx.Put(entry);
            tx.Audit(audit);
            return (DeviceListAppendOutcome.Appended, changed);
        }, cancellationToken);

    public ValueTask<(DeviceListAppendOutcome Outcome, DeviceRecord? Device)> AddDeviceWithEntryAsync(DeviceRecord device, DeviceListEntryRecord entry, RecoveryKeyRecord? recovery,
        AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<(DeviceListAppendOutcome Outcome, DeviceRecord? Device)>(tx =>
        {
            if (!CanAppend(tx, entry)) return (DeviceListAppendOutcome.Conflict, null);
            var existing = tx.Get<DeviceRecord>(device.Id);
            if (existing is not null || HasFingerprint(tx, device)) return (DeviceListAppendOutcome.DeviceStateChanged, existing);
            tx.Put(device);
            tx.Put(entry);
            if (recovery is not null) tx.Put(recovery);
            tx.Audit(audit);
            return (DeviceListAppendOutcome.Appended, device);
        }, cancellationToken);

    public ValueTask<LeaveResponse?> LeaveAsync(string deviceId, DeviceListEntryRecord? entry, DateTimeOffset now, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<LeaveResponse?>(tx =>
        {
            var device = tx.Get<DeviceRecord>(deviceId);
            if (device is null) return new LeaveResponse(0, 0, 0, 0, false);
            if (entry is not null)
            {
                if (!CanAppend(tx, entry)) return null;
                tx.Put(entry);
            }

            var sessions = tx.Remove<SessionRecord>("MachineId", deviceId);
            var sets = tx.Remove<StatisticsSet>("DeviceId", deviceId);
            var copies = tx.Remove<MetadataKeyWrapRecord>("DeviceId", deviceId);
            var automations = tx.Remove<AutomationRecord>("MachineId", deviceId);
            tx.Remove<AutomationRunRecord>("MachineId", deviceId);
            tx.Remove<Publisher>("DeviceId", deviceId);
            tx.Remove<MachineRecord>("DeviceId", deviceId);
            tx.Remove<Cursors>("DeviceId", deviceId);
            if (device.Status != DeviceStatuses.Revoked)
                tx.Put(device with { Status = DeviceStatuses.Revoked, RevokedAt = now, Version = device.Version + 1 });

            tx.Audit(audit with
            {
                Details = FormattableString.Invariant($"{{\"sessions\":{sessions},\"statisticsSets\":{sets},\"keyCopies\":{copies},\"automations\":{automations},\"removedFromList\":{(entry is null ? "false" : "true")}}}"),
            });
            return new LeaveResponse(sessions, sets, copies, automations, entry is not null);
        }, cancellationToken);

    public ValueTask<RecoveryKeyRecord?> GetRecoveryKeyAsync(string deviceId, CancellationToken cancellationToken = default)
        => Read<RecoveryKeyRecord?>(tx => tx.Get<RecoveryKeyRecord>(deviceId), cancellationToken);

    public ValueTask<DeviceRecord?> RefusePendingDeviceAsync(string deviceId, DateTimeOffset now, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<DeviceRecord?>(tx =>
        {
            if (tx.Get<DeviceRecord>(deviceId) is not { Status: DeviceStatuses.Pending } device) return null;
            var changed = device with { Status = DeviceStatuses.Revoked, RevokedAt = now, Version = device.Version + 1 };
            tx.Put(changed);
            tx.Audit(audit);
            return changed;
        }, cancellationToken);

    public ValueTask<InventoryPublication> PublishInventoryAsync(MachineRecord machine, CancellationToken cancellationToken = default)
        => PublishInventoryAsync(machine, null, cancellationToken);

    public ValueTask<InventoryPublication> PublishInventoryAsync(MachineRecord machine, string? nodeName, CancellationToken cancellationToken)
        => Write<InventoryPublication>(tx =>
        {
            var cursor = tx.Get<Cursors>(machine.DeviceId) ?? new Cursors(machine.DeviceId);
            if (machine.InventorySequence <= cursor.Inventory) return new InventoryPublication(cursor.Inventory, false);
            tx.Put(machine);
            tx.Put(cursor with { Inventory = machine.InventorySequence });
            if (!string.IsNullOrEmpty(nodeName) && tx.Get<DeviceRecord>(machine.DeviceId) is { Kind: FleetDeviceKinds.Node } device && device.Name != nodeName)
                tx.Put(device with { Name = nodeName });
            return new InventoryPublication(machine.InventorySequence, true);
        }, cancellationToken);

    public ValueTask<SessionFactsPublication> PublishSessionFactsAsync(string deviceId, long sequence, IReadOnlyList<SessionRecord> facts, CancellationToken cancellationToken = default)
        => Write<SessionFactsPublication>(tx =>
        {
            var outcomes = new List<(SessionRecord, SessionFactOutcome)>();
            foreach (var fact in facts)
            {
                var held = tx.Get<SessionRecord>(fact.Id);
                if (held is not null && (fact.Epoch < held.Epoch || fact.Epoch == held.Epoch && fact.MachineId != held.MachineId))
                    outcomes.Add((held, SessionFactOutcome.Stale));
                else if (held is not null && fact.Epoch == held.Epoch && fact.Version <= held.Version)
                    outcomes.Add((held, SessionFactOutcome.Unchanged));
                else
                {
                    tx.Put(fact);
                    outcomes.Add((fact, SessionFactOutcome.Applied));
                }
            }
            var cursor = tx.Get<Cursors>(deviceId) ?? new Cursors(deviceId);
            if (sequence > cursor.Facts) tx.Put(cursor with { Facts = sequence });
            return new SessionFactsPublication(Math.Max(cursor.Facts, sequence), outcomes);
        }, cancellationToken);

    public ValueTask<IReadOnlyList<SessionRecord>> WithdrawSessionFactsAsync(string deviceId, IReadOnlyList<string> sessionIds, AuditEntry audit,
        CancellationToken cancellationToken = default)
        => Write<IReadOnlyList<SessionRecord>>(tx =>
        {
            var removed = new List<SessionRecord>();
            foreach (var id in sessionIds.Distinct(StringComparer.Ordinal))
            {
                if (tx.Get<SessionRecord>(id) is not { } held || held.MachineId != deviceId) continue;
                tx.Delete(held);
                removed.Add(held);
            }
            if (removed.Count > 0) tx.Audit(audit with { Details = IdsDetails("sessions", [.. removed.Select(x => x.Id)]) });
            return removed;
        }, cancellationToken);

    public ValueTask<FleetPublicationCursors> GetPublicationCursorsAsync(string deviceId, CancellationToken cancellationToken = default)
        => Read<FleetPublicationCursors>(tx =>
        {
            var cursor = tx.Get<Cursors>(deviceId) ?? new Cursors(deviceId);
            return new FleetPublicationCursors(cursor.Facts, cursor.Inventory, cursor.Statistics);
        }, cancellationToken);

    public ValueTask<IReadOnlyList<MachineRecord>> ListMachinesAsync(string organizationId, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<MachineRecord>>(tx => tx.Org<MachineRecord>(organizationId).OrderBy(x => x.DeviceId, StringComparer.Ordinal).ToArray(), cancellationToken);

    public ValueTask<IReadOnlyList<SessionRecord>> ListSessionsAsync(string organizationId, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<SessionRecord>>(tx => tx.Org<SessionRecord>(organizationId).OrderByDescending(x => x.UpdatedAt).ThenBy(x => x.Id, StringComparer.Ordinal).ToArray(), cancellationToken);

    public ValueTask<bool> CreateMetadataKeyAsync(MetadataKeyRecord key, IReadOnlyList<MetadataKeyWrapRecord> wraps, AuditEntry audit,
        CancellationToken cancellationToken = default)
        => Write<bool>(tx =>
        {
            if (tx.Get<MetadataKeyRecord>(key.Id) is not null
                || tx.Find<MetadataKeyRecord>("PersonId", key.PersonId).Any(x => x.SpaceId == key.SpaceId && x.Epoch == key.Epoch)) return false;
            tx.Put(key);
            AddWraps(tx, wraps);
            tx.Audit(audit);
            return true;
        }, cancellationToken);

    private static List<string> AddWraps(CoordinatorTransaction tx, IReadOnlyList<MetadataKeyWrapRecord> wraps)
    {
        var added = new List<string>();
        foreach (var wrap in wraps)
        {
            if (tx.Get<MetadataKeyWrapRecord>(wrap.KeyId, wrap.DeviceId) is not null) continue;
            tx.Put(wrap);
            added.Add(wrap.DeviceId);
        }
        return added;
    }

    public ValueTask<IReadOnlyList<string>> AddMetadataKeyWrapsAsync(IReadOnlyList<MetadataKeyWrapRecord> wraps, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<IReadOnlyList<string>>(tx =>
        {
            var added = AddWraps(tx, wraps);
            if (added.Count > 0) tx.Audit(audit with { Details = IdsDetails("devices", added) });
            return added;
        }, cancellationToken);

    public ValueTask<IReadOnlyList<MetadataKeyWithWraps>> ListMetadataKeysAsync(string personId, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<MetadataKeyWithWraps>>(tx =>
        {
            return tx.Find<MetadataKeyRecord>("PersonId", personId).OrderBy(x => x.SpaceId, StringComparer.Ordinal).ThenBy(x => x.Epoch)
                .Select(key => new MetadataKeyWithWraps(key, tx.Find<MetadataKeyWrapRecord>("KeyId", key.Id)
                    .OrderBy(x => x.CreatedAt).ThenBy(x => x.DeviceId, StringComparer.Ordinal).ToArray())).ToArray();
        }, cancellationToken);

    public ValueTask<TelemetrySettingsRecord?> GetTelemetrySettingsAsync(string organizationId, CancellationToken cancellationToken = default)
        => Read<TelemetrySettingsRecord?>(tx =>
        {
            var settings = tx.Get<TelemetrySettingsRecord>(organizationId);
            return settings is null ? null : settings with { ServerHeaders = Unseal(settings.ServerHeaders, ServerHeadersPurpose, organizationId) };
        }, cancellationToken);

    public ValueTask<bool> SetTelemetrySettingsAsync(TelemetrySettingsRecord settings, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<bool>(tx =>
        {
            if (tx.Get<TelemetrySettingsRecord>(settings.OrganizationId)?.Sequence >= settings.Sequence) return false;
            tx.Put(settings with { ServerHeaders = Seal(settings.ServerHeaders, ServerHeadersPurpose, settings.OrganizationId) });
            tx.Audit(audit);
            return true;
        }, cancellationToken);

    private static IEnumerable<UpdateCampaignRecord> Campaigns(CoordinatorTransaction tx, string org)
        => tx.Org<UpdateCampaignRecord>(org).OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id, StringComparer.Ordinal);

    private static bool Pending(UpdateCampaignMachineRecord machine)
        => machine.State is "pending" or "instructed" or "waiting" or "downloading" or "switching";

    public ValueTask<IReadOnlyList<UpdateCampaignRecord>> ListUpdateCampaignsAsync(string organizationId, int limit, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<UpdateCampaignRecord>>(tx => Campaigns(tx, organizationId).Take(limit).ToArray(), cancellationToken);

    public ValueTask<IReadOnlyList<UpdateCampaignRecord>> ListOutstandingUpdateCampaignsAsync(string organizationId, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<UpdateCampaignRecord>>(tx =>
        {
            return Campaigns(tx, organizationId).Where(c =>
            {
                if (FleetUpdateCampaignStates.IsActive(c.State)) return true;
                if (c.State != "partly_done") return false;
                var machines = tx.Find<UpdateCampaignMachineRecord>("CampaignId", c.Id);
                return machines.Any(Pending) || machines.All(m => m.State is "updated" or "superseded");
            }).ToArray();
        }, cancellationToken);

    public ValueTask<IReadOnlyList<UpdateCampaignRecord>> ListAutomaticUpdateCampaignsAsync(string organizationId, string targetVersion, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<UpdateCampaignRecord>>(tx => Campaigns(tx, organizationId).Where(c => c.Automatic && c.TargetVersion == targetVersion).ToArray(), cancellationToken);

    public ValueTask<UpdateCampaignRecord?> GetUpdateCampaignAsync(string campaignId, CancellationToken cancellationToken = default)
        => Read<UpdateCampaignRecord?>(tx => tx.Get<UpdateCampaignRecord>(campaignId), cancellationToken);

    public ValueTask<IReadOnlyList<UpdateCampaignMachineRecord>> ListUpdateCampaignMachinesAsync(string campaignId, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<UpdateCampaignMachineRecord>>(tx => tx.Find<UpdateCampaignMachineRecord>("CampaignId", campaignId).OrderBy(m => m.DeviceId, StringComparer.Ordinal).ToArray(), cancellationToken);

    public ValueTask<IReadOnlyList<string>> ListUpdateCancellationsAsync(string organizationId, string deviceId, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<string>>(tx =>
        {
            var ids = tx.Find<UpdateCampaignMachineRecord>("DeviceId", deviceId).Where(m => m.CancelPending).Select(m => m.CampaignId).ToHashSet();
            return Campaigns(tx, organizationId).Reverse().Where(c => ids.Contains(c.Id)).Select(c => c.Id).ToArray();
        }, cancellationToken);

    public ValueTask<long> GetLastUpdateSequenceAsync(string organizationId, CancellationToken cancellationToken = default)
        => Read<long>(tx => tx.Org<UpdateCampaignRecord>(organizationId).Where(c => !c.Automatic).Select(c => c.Sequence).DefaultIfEmpty().Max(), cancellationToken);

    public ValueTask<bool> CreateUpdateCampaignAsync(UpdateCampaignRecord campaign, IReadOnlyList<UpdateCampaignMachineRecord> machines, AuditEntry? audit,
        CancellationToken cancellationToken = default)
        => Write<bool>(tx =>
        {
            var campaigns = tx.Org<UpdateCampaignRecord>(campaign.OrganizationId).ToDictionary(c => c.Id);
            if (campaigns.ContainsKey(campaign.Id)
                || FleetUpdateCampaignStates.IsActive(campaign.State) && campaigns.Values.Any(c => FleetUpdateCampaignStates.IsActive(c.State))
                || !campaign.Automatic && campaigns.Values.Any(c => !c.Automatic && c.Sequence == campaign.Sequence)) return false;
            tx.Put(campaign);
            foreach (var machine in machines)
            {
                foreach (var prior in tx.Find<UpdateCampaignMachineRecord>("DeviceId", machine.DeviceId).Where(m => campaigns.ContainsKey(m.CampaignId) && Pending(m)))
                    tx.Put(prior with { State = "superseded", UpdatedAt = campaign.UpdatedAt });
                tx.Put(machine);
            }
            tx.Audit(audit);
            return true;
        }, cancellationToken);

    public ValueTask SaveUpdateCampaignAsync(UpdateCampaignRecord campaign, IReadOnlyList<UpdateCampaignMachineRecord> machines, AuditEntry? audit,
        CancellationToken cancellationToken = default)
        => Write(tx =>
        {
            if (tx.Get<UpdateCampaignRecord>(campaign.Id) is { } current)
                tx.Put(current with { State = campaign.State, ServerState = campaign.ServerState, ServerMessage = campaign.ServerMessage, UpdatedAt = campaign.UpdatedAt });
            foreach (var machine in machines) tx.Put(machine);
            tx.Audit(audit);
        }, cancellationToken);

    public ValueTask<UpdatePolicyRecord?> GetUpdatePolicyAsync(string organizationId, CancellationToken cancellationToken = default)
        => Read<UpdatePolicyRecord?>(tx => tx.Get<UpdatePolicyRecord>(organizationId), cancellationToken);

    public ValueTask<bool> SetUpdatePolicyAsync(UpdatePolicyRecord policy, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<bool>(tx =>
        {
            if (tx.Get<UpdatePolicyRecord>(policy.OrganizationId)?.Sequence >= policy.Sequence) return false;
            tx.Put(policy with { LastCheckAt = null, LastCheckMessage = null });
            tx.Audit(audit);
            return true;
        }, cancellationToken);

    public ValueTask SetUpdatePolicyCheckAsync(string organizationId, DateTimeOffset at, string? message, CancellationToken cancellationToken = default)
        => Write(tx =>
        {
            if (tx.Get<UpdatePolicyRecord>(organizationId) is { } policy) tx.Put(policy with { LastCheckAt = at, LastCheckMessage = message });
        }, cancellationToken);

    public ValueTask AppendAuditAsync(AuditEntry audit, CancellationToken cancellationToken = default)
        => Write(tx => tx.Audit(audit), cancellationToken);

    public ValueTask<IReadOnlyList<AuditRecord>> ListAuditAsync(long afterSequence, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(afterSequence);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        return Read<IReadOnlyList<AuditRecord>>(tx => tx.AuditPage(afterSequence, null, false, limit).Take(limit).ToArray(), cancellationToken);
    }

    public ValueTask<IReadOnlyList<AuditRecord>> QueryAuditAsync(FleetAuditQuery query, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<AuditRecord>>(tx =>
        {
            var limit = Math.Clamp(query.Limit ?? 100, 1, FleetAuditQuery.MaxPage);
            var matches = tx.AuditPage(query.Newest ? null : query.After, query.Newest ? query.Before : null, query.Newest, Math.Max(100, limit)).Where(a =>
            {
                var e = a.Entry;
                if (query.Actions is { Count: > 0 } actions && !actions.Any(pattern => pattern.EndsWith('*') || pattern.EndsWith('.')
                    ? e.Action.StartsWith(pattern.TrimEnd('*'), StringComparison.OrdinalIgnoreCase) : e.Action == pattern)) return false;
                if (query.PersonId is not null && query.PersonId != e.ActorPersonId || query.DeviceId is not null && query.DeviceId != e.ActorDeviceId
                    || query.Target is not null && query.Target != e.Target || query.SourceAddress is not null && query.SourceAddress != e.SourceAddress) return false;
                if (query.Result == FleetAuditResults.Failure ? e.Result == AuditEntry.Success : query.Result is not null && query.Result != e.Result) return false;
                if (a.RecordedAt < query.From || a.RecordedAt >= query.To) return false;
                return query.Text is not { } text || new[] { e.Action, e.Target, e.Details, e.SourceAddress, e.RequestId, e.Result }
                    .Any(value => value?.Contains(text, StringComparison.OrdinalIgnoreCase) == true);
            });
            return matches.Take(limit).ToArray();
        }, cancellationToken);

    public ValueTask<AuditVerification> VerifyAuditAsync(CancellationToken cancellationToken = default)
        => Read<AuditVerification>(tx =>
        {
            var result = AuditChain.Verify(tx.Find<AuditRecord>().OrderBy(a => a.Sequence));
            if (result.IsValid && (result.Count != tx.Head.AuditSequence || (result.HeadHash ?? "") != tx.Head.AuditHash))
                return new AuditVerification(false, result.Count, result.Count + 1, result.HeadHash);
            return result;
        }, cancellationToken);
}
