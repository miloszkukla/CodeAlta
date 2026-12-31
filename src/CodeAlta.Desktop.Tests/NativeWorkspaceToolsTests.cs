using System.Text;
using Avalonia.Input;
using CodeAlta.Catalog;
using CodeAlta.Desktop.Native;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Desktop.Terminals;

namespace CodeAlta.Desktop.Tests;

[TestClass]
public sealed class NativeWorkspaceToolsTests
{
    [TestMethod]
    public async Task Editor_SavesWithOriginalEncodingAndDetectsAnotherWriter()
    {
        var root = Directory.CreateTempSubdirectory("alta-native-files-");
        try
        {
            const string epoch = "editor";
            var catalog = new ProjectCatalog(new CatalogOptions { GlobalRoot = root.CreateSubdirectory("catalog").FullName });
            var project = await catalog.UpsertFromPathAsync(root.CreateSubdirectory("project").FullName);
            var service = new ProjectFilesService(catalog, epoch);
            var path = Path.Combine(project.ProjectPath, "file.txt");
            await File.WriteAllTextAsync(path, "original", Encoding.Unicode);

            var read = await service.ReadAsync(new(epoch, project.Id, "file.txt"), default);
            Assert.AreEqual("ok", read.Status);
            var draft = new FileDraft(project.Id, read) { Text = "first" };
            Assert.IsTrue(draft.Modified);
            Assert.AreEqual("ok", await draft.SaveAsync(service, epoch, default));
            Assert.IsFalse(draft.Modified);
            CollectionAssert.AreEqual(Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("first")).ToArray(),
                await File.ReadAllBytesAsync(path));

            draft.Text = "second";
            Assert.AreEqual("ok", await draft.SaveAsync(service, epoch, default), "The editor should now use the revision of the first save.");
            await File.WriteAllTextAsync(path, "external");
            draft.Text = "in progress";
            Assert.AreEqual("conflict", await draft.SaveAsync(service, epoch, default));
            Assert.AreEqual("conflict", await draft.SaveAsync(service, epoch, default), "Saving again must not bypass a conflict.");
            Assert.IsTrue(draft.Modified);
            Assert.AreEqual("in progress", draft.Text);
            Assert.AreEqual("external", await File.ReadAllTextAsync(path));
        }
        finally { root.Delete(recursive: true); }
    }

    [TestMethod]
    public void TextSearch_SelectsTheMatchInMixedLineEndingsOrClampsAfterAnEdit()
    {
        var item = new FileEntry("test", "test", false, new(3, 3, 2, "ab", 0, 2));
        const string text = "one\r\ntwo\r  ab\n";
        var (start, end) = item.Selection(text);
        Assert.AreEqual("ab", text[start..end]);
        Assert.AreEqual((3, 3), item.Selection("one"));
    }

    [TestMethod]
    public void Git_CommitTakesBothSidesOfARenameAndOnlyTheDestinationOfACopy()
    {
        GitEntry[] entries =
        [
            new(new("new", "old", "renamed", 1, 0, false, "revision")),
            new(new("second", "source", "copied", 1, 0, false, "revision")),
        ];
        CollectionAssert.AreEquivalent(new[] { "old", "new", "second" }, GitEntry.Paths(entries));
        var diff = entries[0].Diff(new("ok", "project", "new", "revision", "before\n", "text", "after\n", "text"));
        StringAssert.Contains(diff, "--- a/old");
        StringAssert.Contains(diff, "+++ b/new");
        StringAssert.Contains(diff, "-before");
        StringAssert.Contains(diff, "+after");
        var binary = entries[0].Diff(new("ok", "project", "new", "revision", null, "binary", "after\n", "text"));
        StringAssert.Contains(binary, "binary");
        Assert.IsFalse(binary.Contains("+after", StringComparison.Ordinal));
    }

    [TestMethod]
    public void Checkout_UsesTheProjectFolderInTheSessionsTreeAndRefusesAnUnrelatedTree()
    {
        var root = Directory.CreateTempSubdirectory("alta-native-checkout-");
        try
        {
            var main = root.CreateSubdirectory("main");
            var project = main.CreateSubdirectory("app").FullName;
            Assert.AreEqual(("ok", (string?)null), WorkspaceTools.ResolveCheckout(project, project));

            var link = main.CreateSubdirectory(Path.Combine(".git", "worktrees", "other")).FullName;
            File.WriteAllText(Path.Combine(link, "commondir"), "../..");
            var other = root.CreateSubdirectory("other");
            File.WriteAllText(Path.Combine(other.FullName, ".git"), $"gitdir: {link}");
            Assert.AreEqual("project_missing", WorkspaceTools.ResolveCheckout(project, other.FullName).Status);
            var app = other.CreateSubdirectory("app").FullName;
            Assert.AreEqual(("ok", app), WorkspaceTools.ResolveCheckout(project, other.FullName));

            var unrelated = root.CreateSubdirectory("clone");
            unrelated.CreateSubdirectory(".git");
            Assert.AreEqual("other_repository", WorkspaceTools.ResolveCheckout(project, unrelated.FullName).Status);
        }
        finally { root.Delete(recursive: true); }
    }

    [TestMethod]
    public void Terminal_TranslatesSpecialKeysButLeavesTextAndFocusNavigationToAvalonia()
    {
        Assert.AreEqual("\x03", TerminalKeys.Encode(WorkspaceTools.ShellKey(Key.C, KeyModifiers.Control), false));
        Assert.AreEqual("\x1b[A", TerminalKeys.Encode(WorkspaceTools.ShellKey(Key.Up, KeyModifiers.None), false));
        Assert.AreEqual("\r", TerminalKeys.Encode(WorkspaceTools.ShellKey(Key.Enter, KeyModifiers.None), false));
        Assert.IsNull(WorkspaceTools.ShellKey(Key.Tab, KeyModifiers.Shift));
        Assert.IsNull(WorkspaceTools.ShellKey(Key.A, KeyModifiers.None));
        Assert.IsNull(WorkspaceTools.ShellKey(Key.Q, KeyModifiers.Control | KeyModifiers.Alt));
        Assert.IsTrue(WorkspaceTools.PrintableText("echo résumé"));
        Assert.IsFalse(WorkspaceTools.PrintableText("echo example\r\n"));
        Assert.IsFalse(WorkspaceTools.PrintableText("\x1b[201~"));
    }
}
