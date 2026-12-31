using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Interactivity;
using CodeAlta.Artifacts;
using CodeAlta.Catalog;
using CodeAlta.Desktop.Artifacts;
using CodeAlta.Desktop.Native;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Plugin.Artifacts;
using CodeAlta.Plugin.DesignSystem;
using CodeAlta.Plugin.Slides;

namespace CodeAlta.Desktop.Tests;

[TestClass]
[DoNotParallelize]
public sealed class NativeArtifactTests
{
    [TestMethod]
    public void ArtifactScope_HonorsTheSessionAndRejectsRemovedMemberships()
    {
        var project = new NativeProject("p", "Library", "/library") { SpaceId = "default", Spaces = ["default", "work", "team"] };
        var session = new NativeSession("s", "Review", "p", "local", null, DateTimeOffset.UtcNow) { Spaces = ["team"] };
        Assert.AreEqual("work", project.ForTab(null, "work").SpaceId);
        Assert.AreEqual("team", project.ForTab(session, "work").SpaceId);
        Assert.AreEqual("work", project.ForTab(session with { Spaces = ["work", "team"] }, "work").SpaceId);
        Assert.ThrowsExactly<InvalidOperationException>(() => project.ForTab(null, "old"));
    }

    [TestMethod]
    public async Task Page_SaveDetectsAConcurrentWriterAndRefusesOutsideFolders()
    {
        using var fixture = new Fixture();
        var page = await fixture.OpenAsync("page");
        var payload = new JsonObject { ["path"] = "index.html", ["content"] = "<h1>Updated</h1>" };
        await ArtifactWindow.ApplyAsync(fixture.Artifacts, fixture.Places, page, "write-file", payload);
        Assert.AreEqual("<h1>Updated</h1>", ArtifactWindow.ReadSource(page.Folder, "index.html"));
        payload["content"] = "Lost update";
        await Assert.ThrowsExactlyAsync<ArtifactConflictException>(() => ArtifactWindow.ApplyAsync(fixture.Artifacts, fixture.Places, page, "write-file", payload));
        Assert.AreEqual("<h1>Updated</h1>", ArtifactWindow.ReadSource(page.Folder, "index.html"));
        Assert.ThrowsExactly<IOException>(() => ArtifactWindow.ReadSource(page.Folder, "../index.html"));
        var outside = await fixture.OpenAsync("page", external: true);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => ArtifactWindow.ApplyAsync(fixture.Artifacts, fixture.Places, outside, "write-file", payload));
    }

    [TestMethod]
    public async Task Slide_UsesTheDeckIdAndExactSourceSpanForEdits()
    {
        using var fixture = new Fixture();
        var view = await fixture.OpenAsync("slides");
        var deck = await ArtifactWindow.ApplyAsync(fixture.Artifacts, fixture.Places, view, "get-deck", new());
        var id = deck.Output!.Value.GetProperty("slides")[0].GetProperty("id").GetString();
        var request = new JsonObject { ["slideId"] = id };
        var source = await ArtifactWindow.ApplyAsync(fixture.Artifacts, fixture.Places, view, "get-slide-source", request);
        var data = source.Output!.Value;
        request["expectedSpanSha256"] = data.GetProperty("spanSha256").GetString();
        request["markdown"] = data.GetProperty("markdown").GetString() + "\nAdded text\n";
        var saved = await ArtifactWindow.ApplyAsync(fixture.Artifacts, fixture.Places, view, "set-slide-source", request);
        Assert.AreNotEqual(view.Revision, saved.Revision);
        var updated = await ArtifactWindow.ApplyAsync(fixture.Artifacts, fixture.Places, view with { Revision = saved.Revision }, "get-slide-source", new() { ["slideId"] = id });
        StringAssert.Contains(updated.Output!.Value.GetProperty("markdown").GetString()!, "Added text");
        Assert.AreEqual("# Heading\nBody", ArtifactPreview.SlideBody("# Heading\n::: notes\nprivate\n:::\nBody"));
    }

    [TestMethod]
    public void DesignSystem_RejectsGuideNamesThatWouldOverwriteDesignOrAnotherGuide()
    {
        Assert.IsNull(ArtifactWindow.DesignDocumentId("docs/Overview.md"), "Lowercasing this ID would overwrite DESIGN.md.");
        Assert.IsNull(ArtifactWindow.DesignDocumentId("docs/overview.md"));
        Assert.IsNull(ArtifactWindow.DesignDocumentId("docs/Foo.md"), "Lowercasing this ID would overwrite docs/foo.md.");
        Assert.IsNull(ArtifactWindow.DesignDocumentId("docs/foo .md"));
        Assert.IsNull(ArtifactWindow.DesignDocumentId("docs/nested/foo.md"));
        Assert.AreEqual("foo", ArtifactWindow.DesignDocumentId("docs/foo.md"));
        Assert.AreEqual("page-1", ArtifactWindow.DesignDocumentId("docs/page-1.md"));
    }

    [TestMethod]
    public async Task DesignSystem_ResolvesColorsAndKeepsGuidelinesWhenSettingAToken()
    {
        using var fixture = new Fixture();
        var view = await fixture.OpenAsync("design-system");
        var guidelines = await ArtifactWindow.ApplyAsync(fixture.Artifacts, fixture.Places, view, "update-guidelines", new() { ["markdown"] = "# Guide" });
        var color = await ArtifactWindow.ApplyAsync(fixture.Artifacts, fixture.Places, view with { Revision = guidelines.Revision },
            "set-token", new() { ["path"] = "color.accent", ["type"] = "color", ["value"] = "#1E40AF" });
        var preview = await ArtifactWindow.ApplyAsync(fixture.Artifacts, fixture.Places, view with { Revision = color.Revision },
            "export-format", new() { ["format"] = "tokens-json" });
        StringAssert.Contains(preview.Output!.Value.GetProperty("content").GetString()!, "color.accent");
        StringAssert.Contains(ArtifactWindow.ReadSource(view.Folder, "DESIGN.md"), "# Guide");
    }

    [TestMethod]
    public Task StaticPreview_SkipsScriptsAndUpdatesTheSelectedSvgLayer() => NativeUiTest.RunAsync(() =>
    {
        var window = new ArtifactWindow();
        Assert.IsNotNull(window.FindControl<TextBox>("Editor"));
        var html = (StackPanel)ArtifactPreview.Render("index.html", "<h1>Title</h1><script>alert('unsafe')</script><p>Body</p>", false, null);
        CollectionAssert.AreEqual(new[] { "Title", "Body" }, html.Children.OfType<TextBlock>().Select(t => t.Text).ToArray());
        string? changed = null;
        var drawing = (StackPanel)ArtifactPreview.Render("index.html", ArtifactPreview.GraphicTemplate, false, value => changed = value);
        var controls = ((StackPanel)drawing.Children.Single()).Children.OfType<WrapPanel>().Single();
        controls.Children.OfType<ComboBox>().Single().SelectedIndex = 0;
        controls.Children.OfType<TextBox>().Single().Text = "#ffcc88";
        controls.Children.OfType<Button>().First().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.IsNotNull(changed);
        StringAssert.Contains(changed, "#ffcc88");
        StringAssert.Contains(changed, "<title>Graphic</title>");
        Assert.IsFalse(changed.Contains("#19233c", StringComparison.Ordinal));
        window.Close();
        return Task.CompletedTask;
    });

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("alta-native-artifacts-");
        private readonly ProjectCatalog _projects;
        private readonly ArtifactsService _rpc;
        internal ArtifactPlaces Places { get; }
        internal ArtifactService Artifacts { get; } = new(new ArtifactServiceOptions
        {
            Types = static () => [new(PageArtifactType.Contribution, "artifacts"), new(SlidesArtifactType.Contribution, SlidesPlugin.Id), new(DesignSystemArtifactType.Contribution, DesignSystemPlugin.Id)],
        });

        internal Fixture()
        {
            var options = new CatalogOptions { GlobalRoot = _root.CreateSubdirectory("catalog").FullName };
            _projects = new ProjectCatalog(options);
            Places = new ArtifactPlaces(_projects, options);
            _rpc = new ArtifactsService(Artifacts, Places, new DesktopArtifactViews(() => new byte[ArtifactOriginSecret.Length]), "test");
        }

        internal async Task<ArtifactViewOpened> OpenAsync(string type, bool external = false)
        {
            var project = await _projects.UpsertFromPathAsync(_root.CreateSubdirectory("project").FullName);
            var folder = Path.Combine(external ? _root.FullName : project.ProjectPath, "artifacts", type);
            await Artifacts.CreateAsync(new ArtifactCreateRequest { Folder = folder, Type = type, Title = "Demo" }, CancellationToken.None);
            var result = await _rpc.OpenAsync(new("test", folder), CancellationToken.None);
            Assert.AreEqual("ok", result.Status);
            return result.View!;
        }

        public void Dispose() => _root.Delete(true);
    }
}
