using Avalonia.Controls;
using Avalonia.VisualTree;
using CodeAlta.Desktop.Native;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Tests;

[TestClass]
[DoNotParallelize]
public sealed class NativeServerAdvancedTests
{
    private static FleetAccessOverview Access() => FleetAccessOverview.Failed("ok", null) with
    {
        Teams = [new("team1", "Blue", [], [], false, true), new("team2", "Red", [], [], false, false)],
        Owners = [new("machine", "node", "Computer", "team", "team1", "Blue", null, false, false, true)],
        Sessions = [new("session1", "Private session", "Computer")],
        People =
        [
            new("p1", "Joined", "member", "active", 1, [], true, false, false, false),
            new("p2", "Former member", "member", "suspended", 1, [], true, false, false, false),
            new("p3", "Invited", "member", "active", 0, [], false, false, false, false),
        ],
    };

    [TestMethod]
    public void GrantScopes_NeverOfferContentAcrossATeamOrOrganization()
    {
        var access = Access();
        var session = NativeServerAdmin.GrantScopes(access, "session.view-content").Single();
        Assert.AreEqual("resource", session.Kind);
        Assert.AreEqual("session:session1", session.Id);
        Assert.IsEmpty(NativeServerAdmin.GrantScopes(access with { Sessions = [] }, "session.view-content"));
        Assert.AreEqual("machine:node", NativeServerAdmin.GrantScopes(access, "machine.logs").Single().Id);
        Assert.AreEqual("machine:node", NativeServerAdmin.GrantScopes(access, "statistics.view-per-person").Single().Id);
        Assert.IsTrue(NativeServerAdmin.GrantScopes(access, "machine.start").Any(o => o.Kind == "organization"));
        Assert.IsEmpty(NativeServerAdmin.GrantScopes(access, "unknown"));
    }

    [TestMethod]
    public void ServiceIdentities_OnlyAllowManagedTeamsOrOrganizationManagers()
    {
        var access = Access();
        Assert.AreEqual("team1", NativeServerAdmin.IdentityOwners(access).Single().Id);
        Assert.IsEmpty(NativeServerAdmin.IdentityOwners(access with { Teams = [] }));
        var owners = NativeServerAdmin.IdentityOwners(access with { Capabilities = ["access.manage"] });
        Assert.IsTrue(owners.Any(o => o.Kind == "organization" && o.Id == null));
        Assert.IsFalse(owners.Any(o => o.Id == "team2"));
    }

    [TestMethod]
    public void SecretCreation_AlreadyHeldAndConcurrentDuplicatesDirectToRotate()
    {
        foreach (var status in new[] { "duplicate_secret", "secret.exists" })
        {
            var failure = Assert.ThrowsExactly<NativeServerException>(() => NativeServerAdmin.Check(status));
            StringAssert.Contains(failure.Message, "Rotate");
        }
    }

    [TestMethod]
    public void SharedProviders_RejectUnmanagedOwnersUnsafeEndpointsAndAccidentalReplacement()
    {
        var access = Access();
        var owner = NativeServerAdmin.IdentityOwners(access).Single();
        NativeServerAdmin.VerifySharedProvider(access, owner, "my-provider", "https://example.invalid/v1");
        foreach (var endpoint in new[] { "https://user@example.invalid", "http://example.invalid", "https://example.invalid/?access=private" })
            Assert.ThrowsExactly<NativeServerException>(() => NativeServerAdmin.VerifySharedProvider(access, owner, "provider", endpoint));
        Assert.ThrowsExactly<NativeServerException>(() => NativeServerAdmin.VerifySharedProvider(access, owner with { Id = "team2" }, "provider", null));
        var existing = access with { Providers = [new("Provider", "team", "Blue", "Original", "anthropic", null, ["alpha"], 1, true)] };
        Assert.ThrowsExactly<NativeServerException>(() => NativeServerAdmin.VerifySharedProvider(existing, owner, "provider", null));
    }

    [TestMethod]
    public void Transfers_ExcludeCurrentOwnersSuspendedAndUnjoinedPeople()
    {
        var access = Access();
        var owner = access.Owners.Single();
        var recipients = NativeServerAdmin.TransferTargets(access, owner);
        Assert.AreEqual("p1", recipients.Single(r => r.Kind == "person").Id);
        Assert.AreEqual("team2", recipients.Single(r => r.Kind == "team").Id);
        Assert.IsEmpty(NativeServerAdmin.TransferTargets(access, owner with { CanAct = false }));
        Assert.IsEmpty(NativeServerAdmin.TransferTargets(access, owner with { Kind = "session" }));
        Assert.IsFalse(NativeServerAdmin.TransferTargets(access, owner with { OwnerKind = "organization" }).Any(r => r.Kind == "organization"));
    }

    [TestMethod]
    public void EnvironmentDefinition_MustBeVerifiedCurrentAndUniquelyNamed()
    {
        var current = new FleetEnvironmentView("id", "prod", 4, ["p1"], ["Joined"], [], [], [], true);
        NativeServerAdmin.VerifyEnvironment([current], current, "prod");
        NativeServerAdmin.VerifyEnvironment([current], null, "dev-2");
        Assert.ThrowsExactly<NativeServerException>(() => NativeServerAdmin.VerifyEnvironment([current], null, "prod"));
        Assert.ThrowsExactly<NativeServerException>(() => NativeServerAdmin.VerifyEnvironment([], null, "a/b"));
        Assert.ThrowsExactly<NativeServerException>(() => NativeServerAdmin.VerifyEnvironment([], current, "prod"));
        foreach (var other in new[] { current with { Version = 5 }, current with { Id = "other" }, current with { Verified = false } })
            Assert.ThrowsExactly<NativeServerException>(() => NativeServerAdmin.VerifyEnvironment([other], current, "prod"));
        Assert.ThrowsExactly<NativeServerException>(() => NativeServerAdmin.VerifyEnvironment([current, current], current, "prod"));
    }

    [TestMethod]
    public void StatisticsQuery_PreservesLocalDaysServerAndGrouping()
    {
        var start = new DateTime(2026, 2, 1);
        var end = new DateTime(2026, 2, 28);
        FleetStatisticsRequest Query(DateTime last, params string[] groups) =>
            NativeServerAdmin.StatisticsQuery("epoch", "remote", start, last, "Europe/Warsaw", groups);
        var query = Query(end, "project", "model", "day");
        Assert.AreEqual("2026-02-01", query.From);
        Assert.AreEqual("2026-02-28", query.To);
        Assert.AreEqual("remote", query.LinkId);
        Assert.AreEqual("Europe/Warsaw", query.TimeZone);
        Assert.ThrowsExactly<NativeServerException>(() => Query(start.AddDays(-1)));
        Assert.ThrowsExactly<NativeServerException>(() => Query(end, "day", "month"));
        Assert.ThrowsExactly<NativeServerException>(() => Query(end, "machine", "model", "project", "day"));
        Assert.ThrowsExactly<NativeServerException>(() => Query(end, "machine", "machine"));
    }

    [TestMethod]
    public async Task StatisticsRows_ReportTruncationAndKeepDifferentCurrenciesSeparate()
    {
        var measures = new FleetStatisticsMeasuresView(100, 1, 0, 3, 10, 4, 1, 2, 1, 0, 0, [new("usd", 5m), new("credits", 7m)]);
        var rows = NativeServerAdmin.StatisticsRows(new("link", "2026-03-01", "2026-03-31", "UTC", ["machine"], measures,
            [new("node1", null, null, null, null, null, null, measures)], [], true));
        var details = await rows[0].Read(default);
        StringAssert.Contains(details, "5 usd");
        StringAssert.Contains(details, "7 credits");
        StringAssert.Contains(details, "omitted");
        Assert.AreEqual("node1", rows[1].Title);
    }

    [TestMethod]
    public Task StatisticsDialog_OfflineFailureStillAllowsChangingTheQuery() => NativeUiTest.RunAsync(() =>
    {
        var link = new FleetServerView("link", "https://example.invalid", "Test", "approved", "online", null, true, []);
        var window = new NativeServerAdmin(new FleetServerService(), "offline", link).CreateWindow("Statistics");
        window.Show();
        try
        {
            var filter = window.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Dates & grouping…");
            Assert.IsTrue(filter.IsEffectivelyEnabled);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });
}
