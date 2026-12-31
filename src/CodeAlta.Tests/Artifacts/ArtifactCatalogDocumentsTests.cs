using CodeAlta.Artifacts;
using CodeAlta.Catalog;
using CodeAlta.Core.Storage;
using CodeAlta.LiveTool;

namespace CodeAlta.Tests.Artifacts;

[TestClass]
public sealed class ArtifactCatalogDocumentsTests
{
    [TestMethod]
    public async Task CardBanner_UsesTheStoredBoardAndHonorsCreateOnlyWrites()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        using var registration = ProfileDocuments.Register(root, new InMemoryProfileDocuments());
        var folder = Path.Combine(root, "artifacts", "deck");
        ProfileFile.WriteAllText(Path.Combine(folder, "generated", "board.json"),
            """{"artboards":[{"id":"cover","file":"cover.html","width":900,"height":600}]}""");
        ProfileFile.WriteAllText(Path.Combine(folder, "cover.html"), "<h1>Cover</h1>");
        var manifest = new ArtifactManifest { Id = Guid.NewGuid().ToString("D"), Type = "page", Entry = "cover.html", Card = new() { Title = "Cover" } };
        ProfileFile.WriteAllBytes(Path.Combine(folder, ArtifactManifest.FileName), ArtifactManifestFile.Write(manifest));
        var target = ArtifactBannerRenderer.ResolveTarget(folder, manifest);
        Assert.AreEqual(("cover.html", 900, 600), (target.TargetPath, target.ViewportWidth, target.ViewportHeight));
        var banner = Path.Combine(folder, ArtifactService.AutoBannerPath);
        await ArtifactBannerRenderer.WriteBannerAtomicallyAsync(folder, [1, 2], overwrite: false, default);
        await Assert.ThrowsExactlyAsync<IOException>(() => ArtifactBannerRenderer.WriteBannerAtomicallyAsync(folder, [3], overwrite: false, default));
        CollectionAssert.AreEqual(new byte[] { 1, 2 }, ProfileFile.ReadAllBytes(banner));
        await ArtifactBannerRenderer.WriteBannerAtomicallyAsync(folder, [4], overwrite: true, default);
        CollectionAssert.AreEqual(new byte[] { 4 }, ProfileFile.ReadAllBytes(banner));
        Assert.IsFalse(Directory.Exists(root));
    }

    [TestMethod]
    public async Task Catalog_ResolvesManagedLocationsAgainstEachClientsOwnRoot()
    {
        var left = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var right = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var profile = new InMemoryProfileDocuments();
        using var first = ProfileDocuments.Register(left, profile);
        using var second = ProfileDocuments.Register(right, profile);
        await using var a = ApplicationDatabase.Create(new CatalogOptions { GlobalRoot = left });
        await using var b = ApplicationDatabase.Create(new CatalogOptions { GlobalRoot = right });
        var original = Path.Combine(left, "artifacts", "deck");
        var expected = Path.Combine(right, "artifacts", "deck");
        await new ArtifactCatalogStore(a).ApplyAsync([new()
        {
            LocationKey = original, LocalPath = original, Scope = ArtifactCatalogScopes.Global, Stamp = "1",
        }], []);

        // The in-memory double keys by absolute path. Simulate opening the same records at the second root.
        profile.Commit(profile.List(left + Path.DirectorySeparatorChar)
            .Select(d => new ProfileChange(Path.Combine(right, Path.GetRelativePath(left, d.Path)), d.Content, Json: true)).ToArray());
        var reader = new ArtifactCatalogStore(b);
        var item = (await reader.QueryAsync(new() { Folder = Path.Combine(right, "artifacts") })).Items.Single();
        Assert.AreEqual(expected, item.LocalPath);
        Assert.AreEqual(expected, item.LocationKey);
        Assert.AreEqual("1", (await reader.ReadStampsAsync(ArtifactCatalogScopes.Global))[expected]);
        await reader.ApplyAsync([], [expected]);
        Assert.IsEmpty((await reader.QueryAsync(new())).Items);
    }

    [TestMethod]
    public async Task Catalog_FiltersAndReplacesIndividualDocumentsWithoutCreatingADatabaseFile()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var profile = new InMemoryProfileDocuments();
        using var registration = ProfileDocuments.Register(root, profile);
        var options = new CatalogOptions { GlobalRoot = root };
        await using var database = ApplicationDatabase.Create(options);
        var store = new ArtifactCatalogStore(database);
        await store.MigrateAsync();
        var item = new ArtifactCatalogItem
        {
            LocationKey = "p1/a", Stamp = "initial", ProjectId = "p1", Scope = ArtifactCatalogScopes.Global,
            Title = "Résumé", Description = "Quarterly revenue", Labels = ["finance"], Type = "page",
            LocalPath = Path.Combine(root, "artifacts", "a"),
        };
        var other = item with { LocationKey = "p2/a", ProjectId = "p2", Title = "Roadmap", Labels = ["ops"] };
        await store.ApplyAsync([item, other], []);
        await using var another = ApplicationDatabase.Create(options);
        var reopened = new ArtifactCatalogStore(another);
        await reopened.MigrateAsync();
        Assert.IsTrue(await reopened.IsConsistentAsync());
        Assert.HasCount(2, await reopened.ReadStampsAsync(ArtifactCatalogScopes.Global));
        var filter = new ArtifactCatalogQuery { Text = "resume rev", Type = "page", Label = "finance", Folder = Path.Combine(root, "artifacts") };
        Assert.AreEqual("p1/a", (await reopened.QueryAsync(filter)).Items.Single().LocationKey);
        Assert.IsEmpty((await reopened.QueryAsync(filter with { Label = "fin" })).Items);
        Assert.IsEmpty((await reopened.QueryAsync(filter with { Folder = Path.Combine(root, "art") })).Items);
        Assert.IsTrue((await reopened.QueryAsync(new() { Limit = 1 })).Truncated);
        await store.ApplyAsync([item with { Stamp = "changed", Title = "Final" }], [other.LocationKey]);
        Assert.AreEqual("changed", (await reopened.ReadStampsAsync(ArtifactCatalogScopes.Global)).Single().Value);
        Assert.IsEmpty((await reopened.QueryAsync(filter)).Items);
        await reopened.ApplyAsync([other], [], replaceAll: true);
        Assert.AreEqual("p2/a", (await store.QueryAsync(new())).Items.Single().LocationKey);
        await store.ResetAsync();
        Assert.IsEmpty((await reopened.QueryAsync(new())).Items);
        Assert.IsFalse(Directory.Exists(root));
    }
}
