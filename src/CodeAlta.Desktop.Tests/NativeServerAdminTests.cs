using Avalonia.Controls;
using CodeAlta.Desktop.Native;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Tests;

[TestClass]
[DoNotParallelize]
public sealed class NativeServerAdminTests
{
    private static readonly FleetServerView Server = new("link", "https://example.invalid", "Test", "approved", "online", null, true, []);

    [TestMethod]
    public void ServerActions_RequireAnApprovedLinkAndAppropriateRole()
    {
        Assert.IsFalse(NativeServerAdmin.Sections(Server with { Link = "pending" }).Any());
        Assert.IsFalse(NativeServerAdmin.Sections(Server with { Connection = "revoked" }).Any());
        var basic = Server with { Controller = false };
        Assert.AreEqual("Spaces", NativeServerAdmin.Sections(basic).Single());
        var admin = new NativeServerAdmin(new FleetServerService(), "offline", basic);
        Assert.ThrowsExactly<NativeServerException>(() => admin.CreateWindow("Policies"));
        Assert.IsTrue(NativeServerAdmin.Sections(Server).Contains("Policies"));
        Assert.IsEmpty(NativeServerAdmin.Roles("owner", []));
        var limited = NativeServerAdmin.Roles("admin", ["access.manage"]);
        Assert.IsFalse(limited.Contains("admin") || limited.Contains("owner"));
        Assert.IsTrue(NativeServerAdmin.Roles("owner", ["access.manage"]).Contains("owner"));
    }

    [TestMethod]
    public void Approvals_NeedAPendingKnownDeviceAndWordsToCompare()
    {
        var device = new FleetDeviceView("id", "work", "node", "pending", true, "sample words", "");
        Assert.IsTrue(NativeServerAdmin.MayApprove(device));
        Assert.IsTrue(NativeServerAdmin.MayApprove(device with { Kind = "controller" }));
        Assert.IsFalse(NativeServerAdmin.MayApprove(device with { Kind = "other" }));
        Assert.IsFalse(NativeServerAdmin.MayApprove(device with { Words = " " }));
        Assert.IsFalse(NativeServerAdmin.MayApprove(device with { Status = "revoked" }));
    }

    [TestMethod]
    public void SignIn_RejectsUnsafeVerificationPagesAndMalformedCodes()
    {
        var code = new FleetSignInCodeView("abc12345", "A1B2", "https://example.invalid/verify", "");
        Assert.IsTrue(NativeServerAdmin.ValidCode(code));
        Assert.IsTrue(NativeServerAdmin.ValidCode(code with { Url = "http://127.0.0.1/verify" }));
        Assert.IsFalse(NativeServerAdmin.ValidCode(code with { Url = "http://example.invalid/" }));
        Assert.IsFalse(NativeServerAdmin.ValidCode(code with { Url = "https://user@example.invalid/" }));
        Assert.IsFalse(NativeServerAdmin.ValidCode(code with { Url = "file:///example" }));
        Assert.IsFalse(NativeServerAdmin.ValidCode(code with { UserCode = "A1\nB2" }));
        Assert.IsFalse(NativeServerAdmin.ValidCode(code with { Handle = "bad-id" }));
        var error = Assert.ThrowsExactly<NativeServerException>(() => NativeServerAdmin.Check("bad://PRIVATE"));
        Assert.IsFalse(error.Message.Contains("PRIVATE", StringComparison.Ordinal));
    }

    [TestMethod]
    public void Budgets_DoNotSilentlyBroadenScopesOrRoundLimits()
    {
        NativeServerAdmin.ScopeTarget[] targets = [new("person", null, "All"), new("project", "1", "demo"), new("project", "2", "demo")];
        var budget = new FleetBudgetView("id", "Test", "project", "2", "demo", "cost", 1, 0, 0, "day", "advisory", "hold", "active", null, 1);
        Assert.AreEqual(2, NativeServerAdmin.BudgetTarget(targets, budget));
        Assert.AreEqual(-1, NativeServerAdmin.BudgetTarget(targets, budget with { ScopeId = "unknown" }));
        Assert.AreEqual(-1, NativeServerAdmin.BudgetTarget(targets, budget with { ScopeKind = "machine" }));
        Assert.AreEqual(1.234567m, NativeServerAdmin.ParseLimit("1.234567", "cost"));
        Assert.AreEqual(20m, NativeServerAdmin.ParseLimit("20", "tokens"));
        Assert.ThrowsExactly<NativeServerException>(() => NativeServerAdmin.ParseLimit("1.2", "tokens"));
        foreach (var value in new[] { "-1", "0", "0.0000001", "1,23", "bad" })
            Assert.ThrowsExactly<NativeServerException>(() => NativeServerAdmin.ParseLimit(value, "cost"));
    }

    [TestMethod]
    public Task PolicyEditor_RoundTripsRestrictionsAndSecretsStartMasked() => NativeUiTest.RunAsync(() =>
    {
        var original = new FleetPolicyRulesView(["a"], ["m*"], "sandbox", ["off"], "hosts", false, false, 10, "default", true, true, false);
        var rules = new NativeServerAdmin.RulesEditor(original).Read();
        CollectionAssert.AreEqual(original.Providers!.ToArray(), rules.Providers!.ToArray());
        CollectionAssert.AreEqual(original.Models!.ToArray(), rules.Models!.ToArray());
        CollectionAssert.AreEqual(original.ToolsOff!.ToArray(), rules.ToolsOff!.ToArray());
        Assert.AreEqual(original, rules with { Providers = original.Providers, Models = original.Models, ToolsOff = original.ToolsOff });
        var explicitFlags = original with { RemoteStarts = true, PublishFacts = false, Models = ["model,with,commas"] };
        Assert.AreEqual(explicitFlags, new NativeServerAdmin.RulesEditor(explicitFlags).Read());
        var secret = NativeServerAdmin.PrivateField();
        Assert.AreNotEqual('\0', secret.PasswordChar);
        Assert.IsFalse(secret.IsUndoEnabled);
        return Task.CompletedTask;
    });

    [TestMethod]
    public void Telemetry_SavedCredentialsNeverFollowAChangedCollectorOrRoute()
    {
        var current = new FleetTelemetryView(true, Server.Url, "http/protobuf", "server", ["metrics"], [new("Authorization", "***")], null, null);
        var request = new FleetTelemetryRequest("offline", Server.Id, true, Server.Url, "http/protobuf", "server", ["metrics"], [new("Authorization", null)], null);
        NativeServerAdmin.ValidateTelemetry(current, request);
        Assert.ThrowsExactly<NativeServerException>(() => NativeServerAdmin.ValidateTelemetry(current, request with { Route = "direct" }));
        Assert.ThrowsExactly<NativeServerException>(() => NativeServerAdmin.ValidateTelemetry(current, request with { Endpoint = "https://other.invalid" }));
        Assert.ThrowsExactly<NativeServerException>(() => NativeServerAdmin.ValidateTelemetry(current, request with { Protocol = "grpc" }));
        Assert.ThrowsExactly<NativeServerException>(() => NativeServerAdmin.ValidateTelemetry(current, request with { Signals = [] }));
        NativeServerAdmin.ValidateTelemetry(current, request with { Endpoint = "https://other.invalid", Headers = [] });
    }

    [TestMethod]
    public Task SignIn_AnUnconfiguredServiceFailsWithoutOpeningABrowser() => NativeUiTest.RunAsync(async () =>
    {
        var admin = new NativeServerAdmin(new FleetServerService(), "offline");
        await Assert.ThrowsExactlyAsync<NativeServerException>(() =>
            admin.ConnectAsync(new Window(), Server.Url, NativeServerAdmin.ConnectMode.SignIn, null, CancellationToken.None));
    });
}
