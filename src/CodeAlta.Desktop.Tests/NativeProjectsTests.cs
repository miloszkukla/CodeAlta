using CodeAlta.Catalog;
using CodeAlta.Desktop.Native;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Desktop.Tests;

[TestClass]
public sealed class NativeProjectsTests
{
    [TestMethod]
    public async Task ArchiveConfirmation_UsesTheReadRevisionAndRequiresANewDecisionAfterARename()
    {
        var root = Directory.CreateTempSubdirectory("alta-native-projects-");
        try
        {
            var epoch = Guid.NewGuid().ToString("D");
            var directory = root.CreateSubdirectory("repository").FullName;
            var catalog = new ProjectCatalog(new CatalogOptions { GlobalRoot = root.CreateSubdirectory("catalog").FullName });
            var project = await catalog.UpsertFromPathAsync(directory);
            await using var reads = new OwnedSessionWorkspace(catalog, new SessionViewJournalStore(catalog.Options));
            var service = new WorkspaceService(reads, catalog, epoch);
            var proposed = await NativeProjects.PrepareArchiveAsync(service, epoch, project, default);
            Assert.IsFalse(proposed.Confirmed);
            Assert.IsTrue(proposed.Archived);
            Assert.IsFalse((await catalog.GetByIdAsync(project.Id))!.Archived);

            var name = await service.ReadProjectNameAsync(new(epoch, project.Id, directory), default);
            var renamed = await service.RenameProjectAsync(new(epoch, project.Id, directory, name.SourcePath!, name.Revision!, "Renamed"), default);
            Assert.AreEqual("ok", renamed.Status);
            Assert.AreEqual("conflict", (await service.ArchiveProjectAsync(proposed with { Confirmed = true }, default)).Status);
            var fresh = await NativeProjects.PrepareArchiveAsync(service, epoch, project, default);
            Assert.AreEqual("ok", (await service.ArchiveProjectAsync(fresh with { Confirmed = true }, default)).Status);
            var archived = (await catalog.GetByIdAsync(project.Id))!;
            Assert.IsTrue(archived.Archived);
            Assert.AreEqual("Renamed", archived.DisplayName);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => NativeProjects.PrepareArchiveAsync(service, epoch, project, default));

            var restore = await NativeProjects.PrepareArchiveAsync(service, epoch, archived, default);
            Assert.IsFalse(restore.Archived);
            Assert.AreEqual("ok", (await service.ArchiveProjectAsync(restore with { Confirmed = true }, default)).Status);
            Assert.IsFalse((await catalog.GetByIdAsync(project.Id))!.Archived);
            Assert.IsTrue(Directory.Exists(directory));
            await service.CloseImportsAsync();
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public void WorktreeRemoval_RequiresAnUnusedUnprotectedCheckoutAndKnownSessionHistory()
    {
        var tree = new WorktreeInventoryItem("/project/check", "check", "topic", "1234567", false, false, false, false,
            "/project/check", false, null, [], 0, null);
        Assert.IsTrue(NativeProjects.CanRemove(tree, true));
        Assert.IsFalse(NativeProjects.CanRemove(tree, false));
        Assert.IsFalse(NativeProjects.CanRemove(tree with { SessionCount = 1 }, true));
        Assert.IsFalse(NativeProjects.CanRemove(tree with { Project = true }, true));
        Assert.IsFalse(NativeProjects.CanRemove(tree with { Main = true }, true));
        Assert.IsFalse(NativeProjects.CanRemove(tree with { Busy = true }, true));
        Assert.IsFalse(NativeProjects.CanRemove(tree with { Locked = true }, true));
        Assert.IsFalse(NativeProjects.CanRemove(tree with { Protection = "reserved" }, true));
    }
}
