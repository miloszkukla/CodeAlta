using CodeAlta.Core.Storage;
using CodeAlta.Desktop.Windows;
using CodeAlta.Testing;

namespace CodeAlta.Desktop.Tests;

[TestClass]
public sealed class DesktopDocumentStorageTests
{
    [TestMethod]
    public void DocumentDesktop_StoresPreferencesAndTabsWithoutALocalCopy()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var local = Path.Combine(root, "native");
        var options = new DesktopLaunchOptions(local, root, new(root, null, null, null));
        Assert.AreEqual(local, options.SettingsRoot);
        using var registered = ProfileDocuments.Register(root, new InMemoryProfileDocuments());
        var settings = options.SettingsRoot;
        Assert.AreEqual(Path.Combine(root, "desktop"), settings);
        Assert.IsTrue((DesktopPreferences.Default with { Zoom = 125 }).Save(settings));
        Assert.AreEqual(125, DesktopPreferences.Load(settings).Zoom);
        Assert.IsTrue(DesktopAppearance.TryCreate("light", "#112233", out var appearance));
        appearance.Save(settings);
        Assert.AreEqual("#112233", DesktopAppearance.Load(settings).BackgroundText);
        var windows = new DesktopWindowsFile { RestoreAtStartup = false };
        Assert.IsTrue(windows.Save(settings));
        Assert.IsFalse(DesktopWindowsFile.Load(settings).RestoreAtStartup);
        Assert.IsFalse(Directory.Exists(root));
    }
}
