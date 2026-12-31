using CodeAlta.Agent;
using CodeAlta.Desktop.Fleet;
using CodeAlta.Desktop.Native;
using CodeAlta.Fleet.NodeApi;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Desktop.Tests;

[TestClass]
public sealed class NativePermissionTests
{
    private static SessionOwnedPermissionSnapshot Remote(FleetPermissionRequest request)
    {
        var attempt = new SessionPermissionHandle("session", request.RunId, request.Id.ToString("N"), request.Id);
        return new(new(request.Id, Guid.NewGuid(), 1, attempt), RemoteSessionHost.ToSnapshot(attempt, request));
    }

    private static FleetPermissionRequest Request(string kind) =>
        new(Guid.NewGuid(), "run", kind, null, null, null, null, DateTimeOffset.UnixEpoch);

    [TestMethod]
    public async Task BrowserFileReview_RequiresAnUnambiguousProviderAndReasonAndAllowsOnlyOnce()
    {
        var permission = Remote(Request("providerAction"));
        var complete = permission.Request with
        {
            ProviderId = new ModelProviderId("local-provider"),
            Reason = "Browser upload of report.pdf",
        };
        AgentPermissionDecisionKind? resolved = null;
        NativeRequest Review(SessionPermissionSnapshot request) => NativeRequests.Permission(new(permission.Handle, request),
            (handle, decision, _, _) =>
            {
                Assert.AreEqual(permission.Handle, handle);
                resolved = decision;
                return ValueTask.FromResult(true);
            });
        foreach (var incomplete in new[]
        {
            complete with { Reason = null },
            complete with { Reason = "  " },
            complete with { Shortened = true },
            complete with { OutsideSandbox = true },
            complete with { Command = "git status" },
            complete with { GrantRoot = "/project" },
            complete with { WorkingDirectory = "/project" },
            complete with { Browser = new("Chromium", "Default", null) },
        })
        {
            var invalid = Review(incomplete);
            CollectionAssert.AreEqual(new[] { "Deny" }, invalid.Choices.ToArray());
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => invalid.RespondAsync("Allow once", default));
            Assert.IsNull(resolved);
        }
        var review = Review(complete);
        StringAssert.Contains(review.Detail, "local-provider");
        StringAssert.Contains(review.Detail, "Browser upload of report.pdf");
        CollectionAssert.AreEqual(new[] { "Allow once", "Deny" }, review.Choices.ToArray());
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => review.RespondAsync("Allow always", default));
        Assert.IsNull(resolved);
        await review.RespondAsync("Allow once", default);
        Assert.AreEqual(AgentPermissionDecisionKind.AllowOnce, resolved);
    }

    [TestMethod]
    public async Task RemotePermission_IncompleteOrShortenedDetailsCannotBeApproved()
    {
        var command = Request("commandExecution") with { Command = "git status", WorkingDirectory = "/project" };
        foreach (var request in new[]
        {
            Request("sessionDeletion"),
            Request("sessionDeletion") with { SessionDeletionDetail = "Archived session" },
            Request("credential"),
            Request("browser"),
            Request("skill") with { SkillServer = "docs", SkillName = "guide" },
            Request("fileChange"),
            Request("unknown"),
            command with { WorkingDirectory = null },
            command with { Shortened = true },
        })
        {
            var snapshot = Remote(request);
            AgentPermissionDecisionKind? resolved = null;
            var review = NativeRequests.Permission(snapshot, (handle, decision, _, _) =>
            {
                Assert.AreEqual(snapshot.Handle, handle);
                resolved = decision;
                return ValueTask.FromResult(true);
            });
            CollectionAssert.AreEqual(new[] { "Deny" }, review.Choices.ToArray(), request.Kind);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => review.RespondAsync("Allow once", default));
            Assert.IsNull(resolved);
            await review.RespondAsync("Deny", default);
            Assert.AreEqual(AgentPermissionDecisionKind.Deny, resolved);
        }
    }

    [TestMethod]
    public async Task RemotePermission_CompleteDeletionDisplaysTargetsAndForwardsTheExactHandle()
    {
        var snapshot = Remote(Request("sessionDeletion") with { SessionDeletionCount = 1, SessionDeletionDetail = "Archived session" });
        var calls = 0;
        var review = NativeRequests.Permission(snapshot, (handle, decision, _, _) =>
        {
            Assert.AreEqual(snapshot.Handle, handle);
            Assert.AreEqual(AgentPermissionDecisionKind.AllowOnce, decision);
            calls++;
            return ValueTask.FromResult(true);
        });
        StringAssert.Contains(review.Detail, "Archived session");
        CollectionAssert.Contains(review.Choices.ToArray(), "Allow once");
        await review.RespondAsync("Allow once", default);
        Assert.AreEqual(1, calls);
    }
}
