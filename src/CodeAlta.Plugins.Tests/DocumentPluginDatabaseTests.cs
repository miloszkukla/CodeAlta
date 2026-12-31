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
        var documents = database.Documents!;
        if (mixed)
        {
            var current = Path.Combine(database.DatabasePath, "bookmarks", "sample.json");
            documents.Commit([new(current, "{}"u8.ToArray(), "", Json: true)]);
        }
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
}
