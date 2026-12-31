using CodeAlta.Core.Storage;
using CodeAlta.Plugin.Browser;

namespace CodeAlta.Desktop.Tests;

[TestClass]
public sealed class BrowserProfileStorageTests
{
    [TestMethod]
    public async Task ManagedNames_AreDiscoverableWithoutCopyingBrowserFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var documents = new InMemoryProfileDocuments();
        using var registration = ProfileDocuments.Register(root, documents);
        await using var pool = new BrowserPool(new BrowserPluginHost(root));
        pool.RememberProfile("work");
        pool.RememberProfile("work");
        CollectionAssert.AreEqual(new[] { "work" }, pool.ProfileNames());
        Assert.IsFalse(Directory.Exists(pool.PersistentRoot));
        Assert.HasCount(1, documents.List(root));
        Assert.ThrowsExactly<ArgumentException>(() => pool.DeleteProfile("../elsewhere"));
        pool.DeleteProfile("work");
        Assert.IsEmpty(pool.ProfileNames());
        Assert.IsEmpty(documents.List(root));
    }
}
