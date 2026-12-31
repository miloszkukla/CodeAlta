using System.Globalization;
using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Catalog;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Desktop.Tests;

[TestClass]
public sealed class DesktopNativeSessionContractTests
{
    [TestMethod]
    [DataRow("global", true)]
    [DataRow("project", true)]
    [DataRow("project", false)]
    public void WorkspaceNativeChild_UsesItsOriginalCatalogAffinityAndPreservesTheNativeWorkspaceOnTheWire(string scope, bool matchingProject)
    {
        var created = new DateTimeOffset(2026, 10, 10, 12, 0, 0, TimeSpan.Zero);
        var rootPath = Path.Combine(Path.GetTempPath(), "root-catalog-project");
        var childPath = Path.Combine(Path.GetTempPath(), "separate-native-child-workspace");
        var binding = new AgentNativeSessionBinding
        {
            SessionId = "child-session", RootOwnerId = "original-owner", RootSessionId = "root-session", RootThreadId = "root-thread", NativeSessionId = "native-session",
            ParentSessionId = "parent-session", ParentThreadId = "parent-thread", ParentTurnId = "spawning-turn", ThreadId = "child-thread", ProviderKey = "native",
            WorkingDirectory = childPath, RootWorkingDirectory = rootPath,
        };
        var session = new AgentSessionMetadata(binding.SessionId, created, created, "Native child", WorkspacePath: childPath, ProviderKey: "native", ParentSessionId: binding.ParentSessionId) { NativeBinding = binding };
        var header = new SessionViewJournalHeader
        {
            SessionId = binding.SessionId, CreatedAt = created, WorkingDirectory = childPath, NativeBinding = binding,
            Kind = scope == "global" ? SessionViewKind.GlobalSession : SessionViewKind.ProjectSession, ProjectRef = scope == "global" ? null : "project",
        };
        var project = new ProjectDescriptor { Id = "project", Slug = "root", Name = "Root", DisplayName = "Root", ProjectPath = matchingProject ? rootPath : childPath };

        var visible = WorkspaceService.WithExistingFolders([project], [session], folder => folder == rootPath);
        Assert.AreSame(session, visible.Sessions.Single());
        var snapshot = WorkspaceService.ProjectSnapshot([project], visible.Sessions, new Dictionary<string, SessionViewJournalHeader> { [binding.SessionId] = header });

        var row = snapshot.Sessions.Single();
        Assert.IsTrue(row.NativeChild is true);
        Assert.AreEqual(rootPath, row.CatalogPath);
        Assert.AreEqual(childPath, row.WorkspacePath);
        Assert.AreEqual(binding.ParentSessionId, row.ParentSessionId);
        Assert.AreEqual(scope == "project" && !matchingProject ? null : scope, row.ScopeKind);
        Assert.AreEqual(scope == "project" && matchingProject ? "project" : null, row.ProjectId);
        Assert.AreEqual(row, JsonSerializer.Deserialize(JsonSerializer.Serialize(row, DesktopJsonContext.Default.WorkspaceSession), DesktopJsonContext.Default.WorkspaceSession));
    }

    [TestMethod]
    public void NativeTargetedStopRpc_PreservesTheExactOriginalRuntimeAttachmentAndNativeRun()
    {
        OwnedAbortRunRequest? owned = null;
        var service = new SessionOperationsService("epoch", _ => throw new AssertFailedException("Passive child send was invoked."),
            _ => throw new AssertFailedException("Unscoped child abort was invoked."), null, _ => throw new AssertFailedException("Passive child compaction was invoked."),
            request => { owned = request; return new(OwnedSessionCommandAdmissionKind.Busy); });
        var expectedRuntimeId = Guid.NewGuid();
        var request = new SessionAbortRunRequest("epoch", "child-stop", "child-session", expectedRuntimeId.ToString("D"), long.MaxValue.ToString(CultureInfo.InvariantCulture), "codex:child-thread:child-turn");
        Assert.AreEqual("stale_epoch", service.AbortRun(request with { ExpectedEpoch = "stale" }, default).Status);
        Assert.AreEqual("invalid_request", service.AbortRun(request with { ExpectedRunId = " codex:child-thread:child-turn" }, default).Status);
        Assert.IsNull(owned);

        Assert.AreEqual("busy", service.AbortRun(request, default).Status);

        Assert.IsNotNull(owned);
        Assert.AreEqual("child-session", owned.SessionId);
        Assert.AreEqual(expectedRuntimeId, owned.ExpectedRuntimeInstanceId);
        Assert.AreEqual(long.MaxValue, owned.ExpectedAttachmentGeneration);
        Assert.AreEqual("codex:child-thread:child-turn", owned.ExpectedRunId);
        Assert.AreEqual(request, JsonSerializer.Deserialize(JsonSerializer.Serialize(request, DesktopJsonContext.Default.SessionAbortRunRequest), DesktopJsonContext.Default.SessionAbortRunRequest));
    }
}
