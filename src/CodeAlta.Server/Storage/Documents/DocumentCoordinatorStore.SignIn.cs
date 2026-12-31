using CodeAlta.Fleet.Protocol;
using CodeAlta.Fleet.Protocol.Api;

namespace CodeAlta.Server.Storage.Documents;

internal sealed partial class DocumentCoordinatorStore
{
    public ValueTask<SignInSettingsRecord?> GetSignInSettingsAsync(string organizationId, CancellationToken cancellationToken = default)
        => Read<SignInSettingsRecord?>(tx =>
        {
            var settings = tx.Get<SignInSettingsRecord>(organizationId);
            return settings is null ? null : settings with { CompanyClientSecret = Unseal(settings.CompanyClientSecret, ClientSecretPurpose, organizationId) };
        }, cancellationToken);

    public ValueTask<bool> SetSignInSettingsAsync(SignInSettingsRecord settings, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<bool>(tx => SaveSettings(tx, settings, null, audit, false) == SignInSettingsWriteOutcome.Set, cancellationToken);

    public ValueTask<SignInSettingsWriteOutcome> SetSignInSettingsAsync(SignInSettingsRecord settings, string? breakGlassPersonId, AuditEntry audit,
        CancellationToken cancellationToken = default)
        => Write<SignInSettingsWriteOutcome>(tx => SaveSettings(tx, settings, breakGlassPersonId, audit, true), cancellationToken);

    private SignInSettingsWriteOutcome SaveSettings(CoordinatorTransaction tx, SignInSettingsRecord settings, string? breakGlass, AuditEntry audit, bool fromDevice)
    {
        bool ActiveOwner(string id) => tx.Get<PersonRecord>(id) is { IsActive: true, Role: PersonRoles.Owner } owner && owner.OrganizationId == settings.OrganizationId;
        if (settings.Version != (tx.Get<SignInSettingsRecord>(settings.OrganizationId)?.Version ?? 0) + 1) return SignInSettingsWriteOutcome.VersionMoved;
        if (fromDevice && (audit.ActorDeviceId is not { } device || audit.ActorPersonId is not { } person || !ActiveOwner(person) || !MayAdd(tx, person, device)))
            return SignInSettingsWriteOutcome.NotOwner;
        if (breakGlass is not null && (!ActiveOwner(breakGlass) || !tx.Find<PasskeyRecord>("PersonId", breakGlass).Any()))
            return SignInSettingsWriteOutcome.BreakGlassWithoutPasskey;
        tx.Put(settings with { CompanyClientSecret = Seal(settings.CompanyClientSecret, ClientSecretPurpose, settings.OrganizationId) });
        tx.Audit(audit);
        return SignInSettingsWriteOutcome.Set;
    }

    private static bool MayAdd(CoordinatorTransaction tx, string person, string device)
        => tx.Get<DeviceRecord>(device) is { Status: DeviceStatuses.Approved, Kind: FleetDeviceKinds.Controller } controller
            && controller.OwnerPersonId == person && tx.Get<PersonRecord>(person) is { IsActive: true };

    private static bool HasWayIn(CoordinatorTransaction tx, string person)
        => tx.Find<LoginRecord>("PersonId", person).Any() || tx.Find<PasskeyRecord>("PersonId", person).Any();

    private static LoginRemovalOutcome Kept(CoordinatorTransaction tx, string organizationId, string personId, WayInRemoval rule, LoginRecord? login, PasskeyRecord? passkey)
    {
        if ((tx.Get<SignInSettingsRecord>(organizationId)?.Version ?? 0) != rule.SettingsVersion) return LoginRemovalOutcome.SettingsChanged;
        var otherKeys = tx.Find<PasskeyRecord>("PersonId", personId).Any(p => p.CredentialId != passkey?.CredentialId);
        if (passkey is not null && rule.KeepBreakGlassPasskey && !otherKeys) return LoginRemovalOutcome.BreakGlassPasskey;
        if (!rule.KeepOwnersLastWayIn || otherKeys && rule.UsableMethods.Contains(FleetSignInMethods.Passkey)) return LoginRemovalOutcome.Removed;
        if (tx.Find<LoginRecord>("PersonId", personId).Any(other => rule.UsableMethods.Contains(other.Method)
            && !(login is not null && other.Issuer == login.Issuer && other.Subject == login.Subject)
            && (other.Method != FleetSignInMethods.Company || rule.CompanyGeneration is null || other.CompanyGeneration == rule.CompanyGeneration)))
            return LoginRemovalOutcome.Removed;
        return tx.Find<DeviceRecord>("OwnerPersonId", personId).Any(d => d.Kind == FleetDeviceKinds.Recovery && d.Status == DeviceStatuses.Approved)
            ? LoginRemovalOutcome.Removed : LoginRemovalOutcome.LastWayIn;
    }

    public ValueTask<LoginRecord?> FindLoginAsync(string organizationId, string issuer, string subject, CancellationToken cancellationToken = default)
        => Read<LoginRecord?>(tx => tx.Get<LoginRecord>(organizationId, issuer, subject), cancellationToken);

    public ValueTask<IReadOnlyList<LoginRecord>> ListLoginsAsync(string personId, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<LoginRecord>>(tx => tx.Find<LoginRecord>("PersonId", personId).OrderBy(l => l.CreatedAt).ThenBy(l => l.Issuer, StringComparer.Ordinal).ToArray(), cancellationToken);

    public ValueTask<LoginLinkOutcome> LinkLoginAsync(LoginRecord login, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<LoginLinkOutcome>(tx =>
        {
            if (tx.Get<LoginRecord>(login.OrganizationId, login.Issuer, login.Subject) is { } held)
                return held.PersonId == login.PersonId ? LoginLinkOutcome.AlreadyLinked : LoginLinkOutcome.LinkedElsewhere;
            tx.Put(login);
            tx.Audit(audit);
            return LoginLinkOutcome.Linked;
        }, cancellationToken);

    public ValueTask<LoginLinkOutcome> LinkLoginAsync(LoginRecord login, WayInAddition addition, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<LoginLinkOutcome>(tx =>
        {
            if (!MayAdd(tx, login.PersonId, addition.DeviceId)) return LoginLinkOutcome.DeviceNotApproved;
            var existing = tx.Get<LoginRecord>(login.OrganizationId, login.Issuer, login.Subject);
            if (existing?.PersonId == login.PersonId) return LoginLinkOutcome.AlreadyLinked;
            if (existing is not null && (tx.Get<PersonRecord>(existing.PersonId) is not { Status: FleetPersonStatuses.Suspended } held || held.OrganizationId != login.OrganizationId))
                return LoginLinkOutcome.LinkedElsewhere;
            if (addition.FirstWayIn && HasWayIn(tx, login.PersonId)) return LoginLinkOutcome.NotFirst;
            tx.Put(login);
            tx.Audit(existing is null ? audit : audit with { Details = $"{{\"from\":\"{System.Text.Json.JsonEncodedText.Encode(existing.PersonId)}\"}}" });
            return existing is null ? LoginLinkOutcome.Linked : LoginLinkOutcome.Moved;
        }, cancellationToken);

    public ValueTask<PasskeyAddOutcome> AddPasskeyAsync(PasskeyRecord passkey, WayInAddition addition, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<PasskeyAddOutcome>(tx =>
        {
            if (!MayAdd(tx, passkey.PersonId, addition.DeviceId)) return PasskeyAddOutcome.DeviceNotApproved;
            if (addition.FirstWayIn && HasWayIn(tx, passkey.PersonId)) return PasskeyAddOutcome.NotFirst;
            if (tx.Get<PasskeyRecord>(passkey.CredentialId) is not null) return PasskeyAddOutcome.Exists;
            tx.Put(passkey);
            tx.Audit(audit);
            return PasskeyAddOutcome.Added;
        }, cancellationToken);

    public ValueTask<LoginRemovalOutcome> RemoveLoginAsync(LoginRecord login, WayInRemoval rule, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<LoginRemovalOutcome>(tx =>
        {
            var result = Kept(tx, login.OrganizationId, login.PersonId, rule, login, null);
            if (result != LoginRemovalOutcome.Removed) return result;
            if (tx.Get<LoginRecord>(login.OrganizationId, login.Issuer, login.Subject)?.PersonId != login.PersonId) return LoginRemovalOutcome.NotFound;
            tx.Delete(login);
            tx.Audit(audit);
            return result;
        }, cancellationToken);

    public ValueTask<LoginRemovalOutcome> RemovePasskeyAsync(PasskeyRecord passkey, WayInRemoval rule, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<LoginRemovalOutcome>(tx =>
        {
            var result = Kept(tx, passkey.OrganizationId, passkey.PersonId, rule, null, passkey);
            if (result != LoginRemovalOutcome.Removed) return result;
            if (tx.Get<PasskeyRecord>(passkey.CredentialId)?.PersonId != passkey.PersonId) return LoginRemovalOutcome.NotFound;
            tx.Delete(passkey);
            tx.Audit(audit);
            return result;
        }, cancellationToken);

    public ValueTask UpdateLoginAsync(LoginRecord login, CancellationToken cancellationToken = default)
        => Write(tx =>
        {
            var held = tx.Get<LoginRecord>(login.OrganizationId, login.Issuer, login.Subject);
            if (held?.PersonId == login.PersonId)
                tx.Put(held with { Email = login.Email, Name = login.Name, Groups = login.Groups, LastSignInAt = login.LastSignInAt, CompanyGeneration = login.CompanyGeneration });
        }, cancellationToken);

    public ValueTask<LoginRecord> CreatePersonWithLoginAsync(PersonRecord person, LoginRecord login, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<LoginRecord>(tx =>
        {
            if (tx.Get<LoginRecord>(login.OrganizationId, login.Issuer, login.Subject) is { } existing) return existing;
            if (tx.Get<PersonRecord>(person.Id) is not null) throw new InvalidOperationException("Duplicate person.");
            tx.Put(person);
            tx.Put(login);
            tx.Audit(audit);
            return login;
        }, cancellationToken);

    public ValueTask<bool> AddPasskeyAsync(PasskeyRecord passkey, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<bool>(tx =>
        {
            if (tx.Get<PasskeyRecord>(passkey.CredentialId) is not null) return false;
            tx.Put(passkey);
            tx.Audit(audit);
            return true;
        }, cancellationToken);

    public ValueTask<PasskeyRecord?> FindPasskeyAsync(string credentialId, CancellationToken cancellationToken = default)
        => Read<PasskeyRecord?>(tx => tx.Get<PasskeyRecord>(credentialId), cancellationToken);

    public ValueTask<IReadOnlyList<PasskeyRecord>> ListPasskeysAsync(string personId, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<PasskeyRecord>>(tx => tx.Find<PasskeyRecord>("PersonId", personId).OrderBy(p => p.CreatedAt).ToArray(), cancellationToken);

    public ValueTask UpdatePasskeyAsync(PasskeyRecord passkey, CancellationToken cancellationToken = default)
        => Write(tx =>
        {
            if (tx.Get<PasskeyRecord>(passkey.CredentialId) is { } current)
                tx.Put(current with { Data = passkey.Data, LastUsedAt = passkey.LastUsedAt });
        }, cancellationToken);

    public ValueTask<bool> RegisterSignedInDeviceAsync(DeviceRecord device, AuditEntry audit, CancellationToken cancellationToken = default)
        => Write<bool>(tx =>
        {
            if (device.OwnerPersonId is not { } id || tx.Get<PersonRecord>(id) is not { IsActive: true } owner || owner.OrganizationId != device.OrganizationId) return false;
            if (tx.Get<DeviceRecord>(device.Id) is not null || HasFingerprint(tx, device)) return false;
            tx.Put(device);
            tx.Audit(audit);
            return true;
        }, cancellationToken);
}
