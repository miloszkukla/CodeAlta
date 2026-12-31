using CodeAlta.Core.Storage;
using CodeAlta.Fleet.Protocol;
using CodeAlta.Fleet.Update;
using CodeAlta.Server.Hosting;
using CodeAlta.Server.Storage;

namespace CodeAlta.Server.Tests;

[TestClass]
public sealed class RavenDbCoordinatorTests
{
    [TestMethod]
    public async Task ServerSetupQueriesAndBackupAreVisibleToAnOpenPeerWithoutDatabaseFiles()
    {
        var url = Environment.GetEnvironmentVariable("CODEALTA_TEST_RAVENDB_URL");
        var database = Environment.GetEnvironmentVariable("CODEALTA_TEST_RAVENDB_DATABASE");
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(database))
            Assert.Inconclusive("Set CODEALTA_TEST_RAVENDB_URL and CODEALTA_TEST_RAVENDB_DATABASE for a local RavenDB test database.");
        var uri = new Uri(url, UriKind.Absolute);
        Assert.IsTrue(uri.IsLoopback && uri.Scheme is "http" or "https");
        var profile = Guid.NewGuid().ToString("N");
        using var external = new TempDirectory();
        var keyFile = Path.Combine(external.Path, "profile.key");
        File.WriteAllBytes(keyFile, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        string? Variable(string key) => key switch
        {
            "CODEALTA_SERVER_STORAGE" => "RavenDB",
            "CODEALTA_RAVENDB_URL" => url,
            "CODEALTA_RAVENDB_DATABASE" => database,
            "CODEALTA_RAVENDB_PROFILE" => profile,
            "CODEALTA_RAVENDB_KEY_FILE" => keyFile,
            _ => null,
        };

        using var left = new TempDirectory();
        using var right = new TempDirectory();
        using var first = ProfileStorage.Open(left.Path, Variable);
        using var second = ProfileStorage.Open(right.Path, Variable);
        var paths = new ServerPaths(left.Path);
        var codes = new SetupCodeStore(paths.SetupCodePath, TimeProvider.System);
        var peerCodes = new SetupCodeStore(new ServerPaths(right.Path).SetupCodePath, TimeProvider.System);
        var code = codes.GetOrCreate(TimeSpan.FromMinutes(5));
        Assert.AreEqual(code, peerCodes.GetOrCreate(TimeSpan.FromMinutes(5)));
        peerCodes.Consume();
        Assert.IsNull(codes.GetCurrent());
        var token = ServerSecretSealer.Create(paths.KeysRoot).Seal("example", "purpose", "org");
        Assert.AreEqual("example", ServerSecretSealer.Create(new ServerPaths(right.Path).KeysRoot).Unseal(token, "purpose", "org"));
        await using var writer = IServerStore.Open(new CoordinatorStoreOptions { DatabasePath = paths.DatabasePath });
        await using var reader = IServerStore.Open(new CoordinatorStoreOptions { DatabasePath = new ServerPaths(right.Path).DatabasePath, ReadOnly = true });
        await writer.InitializeAsync();
        await reader.InitializeAsync();
        Assert.IsNull(await reader.GetOrganizationAsync());

        var now = new DateTimeOffset(2026, 11, 3, 12, 0, 0, TimeSpan.Zero);
        var organization = new OrganizationRecord("org", "Home", now);
        var owner = new PersonRecord("alex", organization.Id, "Alex 🚀", PersonRoles.Owner, now);
        var device = new DeviceRecord("desktop", organization.Id, "Desktop", FleetDeviceKinds.Controller, "key-desktop", "fp-desktop", owner.Id, DeviceStatuses.Approved,
            "desktop", null, now, now, null, 1);
        var entry = new DeviceListEntryRecord(organization.Id, 1, device.Id, FleetDeviceListOperations.Add, device.Id, "{}", "sig", "hash-1", now);
        var audit = new AuditEntry("server.setup", AuditEntry.Success, owner.Id, device.Id, null, "127.0.0.1", "request");
        Assert.IsTrue(await writer.CreateOrganizationAsync(organization, owner, device, entry, audit));
        Assert.AreEqual(organization, await reader.GetOrganizationAsync());
        Assert.AreEqual(owner, (await reader.ListPeopleAsync("org")).Single());
        Assert.IsEmpty(await reader.ListPeopleAsync("ORG"));
        Assert.AreEqual(device, (await reader.ListDevicesAsync("org")).Single());
        Assert.AreEqual(audit, (await reader.ListAuditAsync(0, 10)).Single().Entry);
        Assert.IsTrue((await reader.VerifyAuditAsync()).IsValid);

        var prefix = Path.Combine(right.Path, "coordinator", "personrecord") + Path.DirectorySeparatorChar;
        Assert.HasCount(1, second.Documents!.Query(prefix, new ProfileFilter("OrganizationId", "org")));
        var backup = ServerUpdates.BackupStopped(paths, UpdateVersion.Parse("99.0.0"));
        Assert.IsNotNull(backup);
        Assert.AreEqual(backup, ServerBackups.List(paths).Single().Path);
        await writer.AppendAuditAsync(audit with { Action = "after.backup" });
        Assert.AreEqual(2L, (await reader.VerifyAuditAsync()).Count);
        ServerUpdates.RestoreBackup(paths, backup);
        Assert.AreEqual(1L, (await reader.VerifyAuditAsync()).Count);
        Assert.AreEqual(owner, await reader.GetPersonAsync(owner.Id));
        Assert.IsEmpty(Directory.GetFileSystemEntries(left.Path));
        Assert.IsEmpty(Directory.GetFileSystemEntries(right.Path));
    }
}
