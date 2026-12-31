using CodeAlta.Core.Storage;
using CodeAlta.Storage;

namespace CodeAlta.Hosting.Tests;

[TestClass]
public sealed class ProfileStorageTests
{
    [TestMethod]
    public void DefaultAndExplicitFileSystemLeaveReadOnlyProfilesAlone()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        foreach (var name in new[] { null, " ", "filesystem", " FileSystem " })
        {
            using var storage = ProfileStorage.Open(path, key =>
            {
                Assert.AreEqual("CODEALTA_STORAGE", key);
                return name;
            });
            Assert.IsNull(storage.Documents);
        }

        Assert.IsFalse(Directory.Exists(path));
    }

    [TestMethod]
    public void ServerSelectionIsIndependentAndUnknownProvidersFailClosed()
    {
        static string? Read(string key) => key == "CODEALTA_STORAGE" ? "unknown-sensitive-value" : null;

        Assert.IsInstanceOfType<FileSystemProfileStorage>(ProfileStorageProvider.Select(Read, server: true));
        var error = Assert.ThrowsExactly<IOException>(() => ProfileStorage.Open("profile", Read));
        StringAssert.Contains(error.Message, "CODEALTA_STORAGE");
        Assert.IsFalse(error.Message.Contains("sensitive", StringComparison.Ordinal));
    }
}
