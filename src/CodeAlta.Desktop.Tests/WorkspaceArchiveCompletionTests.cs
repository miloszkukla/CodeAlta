using CodeAlta.Catalog;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Desktop.Tests;

[TestClass]
public sealed class WorkspaceArchiveCompletionTests
{
    [TestMethod]
    public async Task CompletedArchiveEvidence_AllowsImmediateSequentialAdmission()
    {
        var root = Path.Combine(Path.GetTempPath(), "codealta-archive-completion-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var catalog = new ProjectCatalog(new CatalogOptions { GlobalRoot = Path.Combine(root, "global") });
            var project = await catalog.UpsertFromPathAsync(root);
            await using var reads = new OwnedSessionWorkspace(catalog, new SessionViewJournalStore(catalog.Options));
            var epoch = Guid.NewGuid().ToString("D");
            var rpc = new WorkspaceService(reads, catalog, epoch);
            var request = new WorkspaceArchiveProjectRequest(epoch, project.Id, root, false, true, false, null, null);
            try
            {
                // Repeated immediate continuations expose a reply published before its admission slot is released.
                for (var attempt = 0; attempt < 2000; attempt++)
                {
                    var reply = await rpc.ArchiveProjectAsync(request, default);
                    Assert.AreEqual("confirmation_required", reply.Status, $"A completed response must settle admission before request {attempt}.");
                    Assert.IsNotNull(reply.Revision);
                }
            }
            finally { await rpc.CloseImportsAsync(); }
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public async Task AdmittedArchiveWrite_CallerCancellationPreservesAdmissionAndCloseJoinsSettlement()
    {
        var root = Path.Combine(Path.GetTempPath(), "codealta-archive-drain-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var catalog = new ProjectCatalog(new CatalogOptions { GlobalRoot = Path.Combine(root, "global") });
            var project = await catalog.UpsertFromPathAsync(root);
            await using var reads = new OwnedSessionWorkspace(catalog, new SessionViewJournalStore(catalog.Options));
            var epoch = Guid.NewGuid().ToString("D");
            var rpc = new WorkspaceService(reads, catalog, epoch);
            var request = new WorkspaceArchiveProjectRequest(epoch, project.Id, root, false, true, false, null, null);
            var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                var evidence = await rpc.ArchiveProjectAsync(request, default);
                Assert.AreEqual("confirmation_required", evidence.Status);
                rpc.ArchiveWriter = async (write, revision) =>
                {
                    var result = await catalog.SetArchivedAsync(write.ProjectId, write.ProjectPath, write.SourcePath!, revision,
                        write.ExpectedArchived, write.Archived);
                    Assert.AreEqual(ProjectDisplayNameRenameStatus.Updated, result);
                    committed.SetResult();
                    await release.Task;
                    return result;
                };
                using var cancelled = new CancellationTokenSource();
                var waiting = rpc.ArchiveProjectAsync(request with { Confirmed = true, SourcePath = evidence.SourcePath, Revision = evidence.Revision }, cancelled.Token);
                await committed.Task.WaitAsync(TimeSpan.FromSeconds(10));
                cancelled.Cancel();
                await Assert.ThrowsExactlyAsync<TaskCanceledException>(async () => await waiting);
                Assert.IsTrue((await catalog.GetByIdAsync(project.Id))!.Archived);
                Assert.AreEqual("busy", (await rpc.ArchiveProjectAsync(request, default)).Status);
                var drain = rpc.CloseImportsAsync();
                Assert.IsFalse(drain.IsCompleted, "Close must join the admitted writer after its caller stops waiting.");
                release.SetResult();
                await drain.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.AreEqual("closed", (await rpc.ArchiveProjectAsync(request, default)).Status);
            }
            finally { release.TrySetResult(); await rpc.CloseImportsAsync(); }
        }
        finally { Directory.Delete(root, true); }
    }
}
