using CodeAlta.Core.Storage;

namespace CodeAlta.Tests;

[TestClass]
public sealed class ProfileLogTests
{
    [TestMethod]
    public void TwoWriters_AppendAfterEachOther_AndTheCursorFollowsOnlyNewLines()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var path = Path.Combine(root, "logs", "altacli.log");
        Assert.IsNull(ProfileLog.For(path));
        using var registration = ProfileDocuments.Register(root, new InMemoryProfileDocuments());
        var first = ProfileLog.For(path)!;
        var second = ProfileLog.For(path)!;
        Assert.IsNull(first.ReadTail(10, out _));

        first.Append("start\nfirst\n");
        second.Append("second\r\n");
        Assert.AreEqual("first\nsecond\r\n", first.ReadTail(2, out var cursor));
        first.Append("third\n");
        using (var stream = second.OpenWriter())
        {
            stream.Write("fourth "u8);
            stream.Write("🌍"u8);
        }
        Assert.AreEqual("third\nfourth 🌍", first.ReadAfter(ref cursor));
        Assert.AreEqual("", first.ReadAfter(ref cursor));
        Assert.AreEqual("start\nfirst\nsecond\r\nthird\nfourth 🌍", second.ReadTail(20, out _));
        Assert.AreEqual("", second.ReadTail(0, out _));
        Assert.IsFalse(Directory.Exists(root));
    }

    [TestMethod]
    public void Rotation_IsBounded_AndOvertakenReadersResumeAtTheOldestRetainedBatch()
    {
        var documents = new InMemoryProfileDocuments();
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "log");
        var log = new ProfileLog(documents, path, capacity: 3);
        log.Append("old\n");
        Assert.AreEqual("", log.ReadTail(0, out var cursor));
        for (var index = 1; index <= 5; index++) log.Append($"{index}\n");

        Assert.AreEqual(4, documents.List(path + Path.DirectorySeparatorChar).Count);
        Assert.AreEqual("3\n4\n5\n", log.ReadAfter(ref cursor));
        Assert.AreEqual("3\n4\n5\n", log.ReadTail(100, out _));
        log.Append("6\n");
        Assert.AreEqual("6\n", log.ReadAfter(ref cursor));
    }

    [TestMethod]
    public void Tail_ReadsAcrossBatchesAndPages_WithoutSplittingUnicode()
    {
        var documents = new InMemoryProfileDocuments();
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "log");
        var log = new ProfileLog(documents, path);
        var text = new string('a', 8191) + "🌍\n";
        log.Append("old\n");
        log.Append(text);
        for (var index = 0; index < 64; index++) log.Append("b\n");
        Assert.AreEqual(text + string.Concat(Enumerable.Repeat("b\n", 64)), log.ReadTail(65, out _));
    }
}
