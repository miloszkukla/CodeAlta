using System.Text;
using CodeAlta.Catalog.Skills;
using CodeAlta.Core.Storage;

namespace CodeAlta.Catalog.Tests;

[TestClass]
public sealed class ProfileDocumentCatalogTests
{
    [TestMethod]
    public async Task EditorAndSharedReaderSeeCommittedBytesAndRejectStaleRevisions()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var path = Path.Combine(root, "prompts", "agents", "example.md");
        var documents = new InMemoryProfileDocuments();
        using var registered = ProfileDocuments.Register(root, documents);
        var codec = new TextFileCodec();
        Assert.IsTrue(await codec.TryCreateAsync(path, "first", default));
        Assert.IsFalse(await codec.TryCreateAsync(path, "duplicate", default));
        var first = await codec.LoadAsync(path);
        var save = new TextFileSaveRequest(path, "héllo\r\n", Encoding.Unicode, true, first.Revision);

        var updated = await codec.SaveAsync(save);
        Assert.IsFalse(updated.IsConflict);
        var bytes = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(save.Text)).ToArray();
        CollectionAssert.AreEqual(bytes, documents.Get(path)!.Content);
        Assert.AreEqual(save.Text, SharedTextFile.ReadAllText(path));
        Assert.IsTrue((await codec.SaveAsync(save)).IsConflict);
        Assert.IsTrue((await codec.DeleteAsync(path, first.Revision)).IsConflict);
        Assert.IsFalse((await codec.DeleteAsync(path, updated.CurrentRevision)).IsConflict);
        Assert.IsNull(await SharedTextFile.TryReadAllTextAsync(path, default));
        Assert.IsFalse(Directory.Exists(root));
    }

    [TestMethod]
    public async Task SkillDiscoveryReadsNestedDocumentsAndHonorsIgnoreRulesWithoutADirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        using var registered = ProfileDocuments.Register(root, new InMemoryProfileDocuments());
        var skills = Path.Combine(root, "skills");
        var catalog = new SkillCatalog();
        SharedTextFile.WriteAllText(Path.Combine(skills, ".gitignore"), "private/\n");
        SharedTextFile.WriteAllText(Path.Combine(skills, "private", "SKILL.md"), "---\nname: private\ndescription: Hidden.\n---\nContent.");
        var file = Path.Combine(skills, "team", "public", "SKILL.md");
        SharedTextFile.WriteAllText(file, "---\nname: public\ndescription: Visible.\n---\nContent.");

        var skill = (await catalog.ListAsync([skills])).Single();
        Assert.AreEqual("public", skill.Name);
        Assert.AreEqual("Visible.", skill.Description);
        await SharedTextFile.WriteAllTextAsync(file, "---\nname: public\ndescription: Changed.\n---\nContent.", default);
        Assert.AreEqual("Changed.", (await catalog.ListAsync([skills])).Single().Description);
        Assert.IsFalse(Directory.Exists(root));
    }
}
