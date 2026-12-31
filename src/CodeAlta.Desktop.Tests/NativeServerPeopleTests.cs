using CodeAlta.Desktop.Native;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Tests;

[TestClass]
[DoNotParallelize]
public sealed class NativeServerPeopleTests
{
    private static readonly FleetAccessPersonView Me = new("me", "Maria", "admin", "active", 1, [], true, true, false, false);
    private static readonly FleetAccessPersonView Other = new("leaving", "Mia", "member", "active", 2, [], true, false, false, false);
    private static readonly FleetAccessTeamView Team = new("team", "Infra",
        [new("id-one", "Same name", "member"), new("id-two", "Same name", "maintainer")], [], false, true);

    private static FleetAccessOverview Access() => FleetAccessOverview.Failed("ok", null) with
    {
        Me = Me, Teams = [Team], Capabilities = ["access.manage"],
        People =
        [
            Me, Other, Other with { Id = "past", Status = "suspended" }, Other with { Id = "invited", Joined = false },
        ],
    };

    [TestMethod]
    public void Deprovisioning_RequiresManagementPermissionAndProtectsOwnersAdminsAndSelf()
    {
        var access = Access();
        Assert.IsTrue(NativeServerAdmin.MayManagePerson(access, Other));
        Assert.IsFalse(NativeServerAdmin.MayManagePerson(access with { Capabilities = [] }, Other));
        Assert.IsFalse(NativeServerAdmin.MayManagePerson(access with { Me = null }, Other));
        Assert.IsFalse(NativeServerAdmin.MayManagePerson(access, Other with { Status = "suspended" }));
        Assert.IsFalse(NativeServerAdmin.MayManagePerson(access, Me));
        Assert.IsFalse(NativeServerAdmin.MayManagePerson(access, Other with { Id = Me.Id }));
        foreach (var role in new[] { "owner", "admin" })
        {
            var protectedPerson = Other with { Role = role };
            Assert.IsFalse(NativeServerAdmin.MayManagePerson(access, protectedPerson));
            Assert.IsTrue(NativeServerAdmin.MayManagePerson(access with { Me = Me with { Role = "owner" } }, protectedPerson));
        }
    }

    [TestMethod]
    public void Successors_ExcludeDepartingSuspendedAndUnclaimedAccounts()
    {
        var access = Access();
        var choices = NativeServerAdmin.Successors(access, Other);
        Assert.AreEqual("me", choices.Single(t => t.Kind == "person").Id);
        Assert.AreEqual("team", choices.Single(t => t.Kind == "team").Id);
        Assert.IsNull(choices.Single(t => t.Kind == "organization").Id);
        Assert.IsEmpty(NativeServerAdmin.Successors(access, Me));
    }

    [TestMethod]
    public void AccessProposal_ReviewBindsTheExactChangeAndRejectsUnsupportedDetails()
    {
        var access = Access();
        var proposal = new FleetAccessProposalView("id", "Maria", "session", "role", "No changes",
            """{"personId":"leaving","role":"auditor"}""", "open", DateTimeOffset.UtcNow);
        var text = NativeServerAdmin.ProposalReview(access, proposal);
        Assert.IsNotNull(text);
        StringAssert.Contains(text, "leaving");
        StringAssert.Contains(text, "member → auditor");
        Assert.IsNull(NativeServerAdmin.ProposalReview(access, proposal with { State = "applied" }));
        Assert.IsNull(NativeServerAdmin.ProposalReview(access with { Capabilities = [] }, proposal));
        foreach (var payload in new[]
        {
            """{"personId":"leaving","role":"owner"}""",
            """{"personId":"leaving","role":"auditor","role":"guest"}""",
            """{"personId":"leaving","role":"guest","extra":"hidden"}""",
            "invalid",
        }) Assert.IsNull(NativeServerAdmin.ProposalReview(access, proposal with { Payload = payload }));

        var actual = new CodeAlta.Fleet.Protocol.Api.AccessProposalDto(proposal.Id, "me", proposal.SessionId, proposal.Kind, proposal.Summary,
            proposal.Payload, proposal.State, proposal.CreatedAt, null, null);
        Assert.IsTrue(FleetServerService.MatchesReview(actual, proposal));
        Assert.IsFalse(FleetServerService.MatchesReview(actual with { Payload = "{}" }, proposal));
        Assert.IsFalse(FleetServerService.MatchesReview(actual with { State = "dismissed" }, proposal));
        Assert.IsFalse(FleetServerService.MatchesReview(actual with { SessionId = "other" }, proposal));
    }

    [TestMethod]
    public void Rotation_PreservesExplicitOrderAndValidatesShiftHoursAndMembership()
    {
        string[] ids = ["id-two", "id-one"];
        CollectionAssert.AreEqual(ids, NativeServerAdmin.RotationOrder(Team, ids, 12));
        foreach (var hours in new decimal?[] { null, 0, 1.5m, 169 })
            Assert.ThrowsExactly<NativeServerException>(() => NativeServerAdmin.RotationOrder(Team, ids, hours));
        Assert.ThrowsExactly<NativeServerException>(() => NativeServerAdmin.RotationOrder(Team with { CanManage = false }, ids, 12));
        Assert.ThrowsExactly<NativeServerException>(() => NativeServerAdmin.RotationOrder(Team, ["id-two", "id-two"], 1));
        Assert.ThrowsExactly<NativeServerException>(() => NativeServerAdmin.RotationOrder(Team, ["outsider"], 168));
        Assert.ThrowsExactly<NativeServerException>(() => NativeServerAdmin.RotationOrder(Team, [], 24));
    }

    [TestMethod]
    public void RoleMappings_RejectAmbiguityUnknownPrivilegesAndRefusingEveryone()
    {
        var group = new FleetSignInGroupRoleView("Infra", "admin");
        NativeServerAdmin.VerifyRoleSettings("custom:groups", [group, new("infra", "member")], "refuse");
        Assert.ThrowsExactly<NativeServerException>(() => NativeServerAdmin.VerifyRoleSettings("groups", [group, new(" Infra ", "auditor")], "member"));
        Assert.ThrowsExactly<NativeServerException>(() => NativeServerAdmin.VerifyRoleSettings("groups", [group with { Role = "owner" }], "member"));
        Assert.ThrowsExactly<NativeServerException>(() => NativeServerAdmin.VerifyRoleSettings("groups", [group], "owner"));
        Assert.ThrowsExactly<NativeServerException>(() => NativeServerAdmin.VerifyRoleSettings("groups", [], "refuse"));
        Assert.ThrowsExactly<NativeServerException>(() => NativeServerAdmin.VerifyRoleSettings("bad\nclaim", [], "member"));
    }

    [TestMethod]
    public void RedirectPort_KeepsAnUnchangedPortAndExplicitlyClearsAnOldOne()
    {
        Assert.IsNull(NativeServerAdmin.RedirectPortChange("8123", 8123));
        Assert.IsNull(NativeServerAdmin.RedirectPortChange("", null));
        Assert.AreEqual(0, NativeServerAdmin.RedirectPortChange("", 8123));
        Assert.AreEqual(9000, NativeServerAdmin.RedirectPortChange("9000", null));
        foreach (var port in new[] { "0", "1023", "-5", "65536", "abc" })
            Assert.ThrowsExactly<NativeServerException>(() => NativeServerAdmin.RedirectPortChange(port, null));
    }

    [TestMethod]
    public Task SignInEditor_RoundTripsGroupNamesOrderAndRoles() => NativeUiTest.RunAsync(() =>
    {
        var settings = new FleetSignInSettingsView([], "https://example.invalid", "client", true, null, "custom:groups",
            [new("Ops, offshore", "guest"), new("QA", "auditor")], false, 1, null, [], [], false, "refuse", 8123);
        var editor = new NativeServerAdmin.CompanyRoleEditor(settings);
        var edited = editor.Read(settings.RedirectPort);
        Assert.AreEqual(settings.GroupsClaim, edited.Claim);
        Assert.AreEqual(settings.NewPersonRole, edited.Fallback);
        CollectionAssert.AreEqual(settings.GroupRoles, edited.Groups);
        Assert.IsNull(edited.PortChange);
        return Task.CompletedTask;
    });
}
