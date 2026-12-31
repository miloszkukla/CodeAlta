using System.Text.Json.Serialization;

namespace CodeAlta.Server.Storage.Documents;

internal sealed record Cursors(string DeviceId, long Facts = 0, long Inventory = 0, long Statistics = 0);
internal sealed record Publisher(string DeviceId, string OrganizationId, string Generation, DateTimeOffset PublishedAt);
internal sealed record StatisticsSet(string DeviceId, string OrganizationId, StatisticsSetRecord Set);
internal sealed record ProviderWrap(string ProviderId, string DeviceId, string Wrapped);
internal sealed record GrantWrap(string GrantId, string DeviceId, string Sealed, string Wrapped);
internal sealed record TransferWrap(string TransferId, string DeviceId, string Sealed, string Wrapped);
internal sealed record ClaimFloor(string OrganizationId, string AutomationId, DateTimeOffset Before);
internal sealed record Allowance(string BudgetId, long PeriodStart, string DeviceId, long Granted, DateTimeOffset UpdatedAt);

internal static class CoordinatorKeys
{
    internal static object[] Of(object record) => record switch
    {
        OrganizationRecord => [],
        PersonRecord x => [x.Id],
        DeviceRecord x => [x.Id],
        DeviceListEntryRecord x => [x.OrganizationId, x.Sequence],
        EnrollmentTokenRecord x => [x.TokenHash],
        MachineRecord x => [x.DeviceId],
        SessionRecord x => [x.Id],
        MetadataKeyRecord x => [x.Id],
        MetadataKeyWrapRecord x => [x.KeyId, x.DeviceId],
        RecoveryKeyRecord x => [x.DeviceId],
        AuditRecord x => [x.Sequence],
        TelemetrySettingsRecord x => [x.OrganizationId],
        UpdateCampaignRecord x => [x.Id],
        UpdateCampaignMachineRecord x => [x.CampaignId, x.DeviceId],
        UpdatePolicyRecord x => [x.OrganizationId],
        TeamRecord x => [x.Id],
        TeamMemberRecord x => [x.TeamId, x.PersonId],
        ServiceIdentityRecord x => [x.Id],
        GrantRecord x => [x.Id],
        ResourceOwnerRecord x => [x.OrganizationId, x.ResourceKind, x.ResourceId],
        ScopeProviderRecord x => [x.Id],
        TransferRecord x => [x.Id],
        AccessDocumentRecord x => [x.OrganizationId, x.Number],
        AccessProposalRecord x => [x.Id],
        AutomationRecord x => [x.OrganizationId, x.AutomationId, x.MachineId],
        AutomationRunRecord x => [x.OrganizationId, x.RunId],
        BudgetRecord x => [x.Id],
        BudgetHoldRecord x => [x.Id],
        NotificationRecord x => [x.Id],
        MachineHealthRecord x => [x.DeviceId, x.Kind, x.Subject],
        FleetSecretRecord x => [x.Id],
        FleetSecretCopyRecord x => [x.SecretId, x.DeviceId],
        FleetEnvironmentRecord x => [x.Id],
        FleetApprovalRecord x => [x.Id],
        FleetSecretUseRecord x => [x.SecretId, x.MachineId, x.RunId, x.Version],
        HookRecord x => [x.HookId],
        HookEventRecord x => [x.DeliveryId],
        OnCallRotationRecord x => [x.OrganizationId, x.TeamId],
        PolicyDocumentRecord x => [x.OrganizationId, x.Number],
        SignInSettingsRecord x => [x.OrganizationId],
        LoginRecord x => [x.OrganizationId, x.Issuer, x.Subject],
        PasskeyRecord x => [x.CredentialId],
        Publisher x => [x.DeviceId],
        StatisticsSet x => [x.DeviceId, x.Set.SessionId],
        Cursors x => [x.DeviceId],
        ProviderWrap x => [x.ProviderId, x.DeviceId],
        GrantWrap x => [x.GrantId, x.DeviceId],
        TransferWrap x => [x.TransferId, x.DeviceId],
        ClaimFloor x => [x.OrganizationId, x.AutomationId],
        Allowance x => [x.BudgetId, x.PeriodStart, x.DeviceId],
        _ => throw new InvalidOperationException("Unknown coordinator record type."),
    };
}

[JsonSerializable(typeof(CoordinatorHead))]
[JsonSerializable(typeof(OrganizationRecord))]
[JsonSerializable(typeof(PersonRecord))]
[JsonSerializable(typeof(DeviceRecord))]
[JsonSerializable(typeof(DeviceListEntryRecord))]
[JsonSerializable(typeof(EnrollmentTokenRecord))]
[JsonSerializable(typeof(MachineRecord))]
[JsonSerializable(typeof(SessionRecord))]
[JsonSerializable(typeof(MetadataKeyRecord))]
[JsonSerializable(typeof(MetadataKeyWrapRecord))]
[JsonSerializable(typeof(RecoveryKeyRecord))]
[JsonSerializable(typeof(AuditRecord))]
[JsonSerializable(typeof(TelemetrySettingsRecord))]
[JsonSerializable(typeof(UpdateCampaignRecord))]
[JsonSerializable(typeof(UpdateCampaignMachineRecord))]
[JsonSerializable(typeof(UpdatePolicyRecord))]
[JsonSerializable(typeof(TeamRecord))]
[JsonSerializable(typeof(TeamMemberRecord))]
[JsonSerializable(typeof(ServiceIdentityRecord))]
[JsonSerializable(typeof(GrantRecord))]
[JsonSerializable(typeof(ResourceOwnerRecord))]
[JsonSerializable(typeof(ScopeProviderRecord))]
[JsonSerializable(typeof(TransferRecord))]
[JsonSerializable(typeof(AccessDocumentRecord))]
[JsonSerializable(typeof(AccessProposalRecord))]
[JsonSerializable(typeof(AutomationRecord))]
[JsonSerializable(typeof(AutomationRunRecord))]
[JsonSerializable(typeof(BudgetRecord))]
[JsonSerializable(typeof(BudgetHoldRecord))]
[JsonSerializable(typeof(NotificationRecord))]
[JsonSerializable(typeof(MachineHealthRecord))]
[JsonSerializable(typeof(FleetSecretRecord))]
[JsonSerializable(typeof(FleetSecretCopyRecord))]
[JsonSerializable(typeof(FleetEnvironmentRecord))]
[JsonSerializable(typeof(FleetApprovalRecord))]
[JsonSerializable(typeof(FleetSecretUseRecord))]
[JsonSerializable(typeof(HookRecord))]
[JsonSerializable(typeof(HookEventRecord))]
[JsonSerializable(typeof(OnCallRotationRecord))]
[JsonSerializable(typeof(PolicyDocumentRecord))]
[JsonSerializable(typeof(SignInSettingsRecord))]
[JsonSerializable(typeof(LoginRecord))]
[JsonSerializable(typeof(PasskeyRecord))]
[JsonSerializable(typeof(Publisher))]
[JsonSerializable(typeof(StatisticsSet))]
[JsonSerializable(typeof(Cursors))]
[JsonSerializable(typeof(ProviderWrap))]
[JsonSerializable(typeof(GrantWrap))]
[JsonSerializable(typeof(TransferWrap))]
[JsonSerializable(typeof(ClaimFloor))]
[JsonSerializable(typeof(Allowance))]
internal sealed partial class CoordinatorJson : JsonSerializerContext;
