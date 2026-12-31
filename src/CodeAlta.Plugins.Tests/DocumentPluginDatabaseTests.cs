using CodeAlta.Catalog;
using CodeAlta.Core.Storage;

namespace CodeAlta.Plugins.Tests;

[TestClass]
public sealed class DocumentPluginDatabaseTests
{
    [TestMethod]
    [DataRow("head.json", false)]
    [DataRow("pages/0000000000.json", false)]
    [DataRow("owners/sample_.json", false)]
    [DataRow("head.json", true)]
    public async Task EarlierPluginSqlLayout_IsRejectedWithoutChangingAnyRecords(string marker, bool mixed)
    {
        using var temp = new TestTempDirectory();
        await using var application = PrivateApplicationDatabase.Create(temp.Path, inMemory: true);
        var database = application.Database;
        if (mixed)
        {
            var plugin = new PluginDatabase(database, "builtin:sample");
            await plugin.Collection("notes", PluginRecordTestJsonContext.Default.PluginTestNote).PutAsync("1", new("Current", 1));
        }
        var documents = database.Documents!;
        var root = Path.Combine(database.DatabasePath, "plugin-sql") + Path.DirectorySeparatorChar;
        var path = root + marker.Replace('/', Path.DirectorySeparatorChar);
        documents.Commit([new(path, "{}"u8.ToArray(), "", Json: true)]);
        var before = documents.List(database.DatabasePath + Path.DirectorySeparatorChar).Select(item => (item.Path, item.Version)).ToArray();
        using var registration = ProfileDocuments.Register(application.Directory, documents);

        var error = Assert.ThrowsExactly<InvalidDataException>(() =>
            new ApplicationDatabase(new ApplicationDatabaseOptions { DatabasePath = database.DatabasePath }));
        StringAssert.Contains(error.Message, "empty profile");
        CollectionAssert.AreEquivalent(before, documents.List(database.DatabasePath + Path.DirectorySeparatorChar).Select(item => (item.Path, item.Version)).ToArray());
    }

    [TestMethod]
    public async Task RecordsAreIndividuallyQueryableWithoutSqlitePages()
    {
        using var temp = new TestTempDirectory();
        await using var application = PrivateApplicationDatabase.Create(temp.Path, inMemory: true);
        var database = application.Database;
        var plugin = new PluginDatabase(database, "builtin:sample");
        var notes = plugin.Collection("notes", PluginRecordTestJsonContext.Default.PluginTestNote);
        await notes.PutAsync("alpha", new("First", 1));
        var version = await notes.PutAsync("beta", new("Second", 2));
        var root = database.DatabasePath + Path.DirectorySeparatorChar;
        var store = database.Documents!;
        Assert.HasCount(2, store.ListMetadata(root));
        var selected = store.Query(root, new ProfileFilter("Value.Priority", 2)).Single();
        Assert.AreEqual(version, selected.Version);
        Assert.IsTrue(selected.Path.Contains(Path.DirectorySeparatorChar + "records" + Path.DirectorySeparatorChar, StringComparison.Ordinal));
        await notes.PutAsync("alpha", new("Edited", 3));
        Assert.AreEqual(version, store.Stat(selected.Path)!.Version);
        Assert.IsFalse(File.Exists(database.DatabasePath));
        await Assert.ThrowsExactlyAsync<NotSupportedException>(async () =>
            await database.ReadAsync("plugin:sample", (_, _) => ValueTask.FromResult(0)));
    }
}
