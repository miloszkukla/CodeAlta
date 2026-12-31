using System.Text.Json.Nodes;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using CodeAlta.Artifacts;
using CodeAlta.Catalog;
using CodeAlta.Desktop.Artifacts;
using CodeAlta.Desktop.Native;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Plugin.Slides;

namespace CodeAlta.Desktop.Tests;

[TestClass]
[DoNotParallelize]
public sealed class NativeVisualArtifactTests
{
    [TestMethod]
    public void Drawing_PreservesTheViewBoxAndPageAroundEditsAndRestoresExactSource()
    {
        const string prefix = "<h1>Title</h1>";
        const string svg = """
            <svg xmlns="http://www.w3.org/2000/svg" viewBox="-20 40 400 240">
              <rect id="base" x="-4" y="52" width="100" height="82" fill="#227733"/>
              <ellipse cx="70" cy="80" rx="50" ry="20"/>
              <circle cx="60%" cy="80" r="15"/>
              <path d="M1 2L5 8" />
            </svg>
            """;
        const string source = prefix + svg + "<p>Suffix</p>";
        var drawing = new SvgDrawing(source, prefix.Length, prefix.Length + svg.Length);
        Assert.AreEqual(2, drawing.Layers.Count, "Relative coordinates cannot be safely edited as absolute positions.");
        drawing.Select(0);
        Assert.AreEqual(new Rect(16, 12, 100, 82), drawing.Bounds(drawing.Selected!));
        Assert.IsTrue(drawing.SetBounds(new Rect(12, 18, 110, 75)));
        Assert.AreEqual("-8", drawing.Selected!.Attribute("x")!.Value);
        Assert.AreEqual("58", drawing.Selected!.Attribute("y")!.Value);
        Assert.IsTrue(drawing.Order(1));
        Assert.AreEqual("base", drawing.Layers[1].Attribute("id")!.Value);
        Assert.IsTrue(drawing.Duplicate());
        Assert.IsNull(drawing.Selected!.Attribute("id"), "A second SVG ID would invalidate references.");
        Assert.IsTrue(drawing.SetFill("#9988bb"));
        Assert.IsTrue(drawing.Remove());
        StringAssert.StartsWith(drawing.Source, prefix);
        StringAssert.EndsWith(drawing.Source, "<p>Suffix</p>");
        StringAssert.Contains(drawing.Source, "M1 2L5 8");
        StringAssert.Contains(drawing.Source, "60%");
        while (drawing.CanUndo) Assert.IsTrue(drawing.Step(-1));
        Assert.AreEqual(source, drawing.Source);
        Assert.IsTrue(drawing.Step(1));
        Assert.IsTrue(drawing.CanRedo);
        Assert.IsTrue(drawing.Add("rect"));
        Assert.IsFalse(drawing.CanRedo, "A new edit must invalidate the abandoned redo history.");
        Assert.IsFalse(drawing.SetFill("url(https://invalid.example)"));
    }

    [TestMethod]
    public Task Drawing_DragsResizesAndUndoesUsingTheNativeCanvas() => NativeUiTest.RunAsync(() =>
    {
        const string source = """<svg viewBox="0 0 400 240"><rect x="50" y="40" width="100" height="80" fill="#127799"/></svg>""";
        var drawing = new SvgDrawing(source, 0, source.Length);
        var changed = new List<string>();
        var editor = new SvgEditor(drawing, changed.Add);
        var window = new Window { Width = 620, Height = 670, Content = editor.Content };
        window.Show();
        try
        {
            window.UpdateLayout();
            var canvas = (Canvas)editor.Content.Children.OfType<Viewbox>().Single().Child!;
            Point Screen(double x, double y) => canvas.TranslatePoint(new Point(x, y), window)!.Value;
            void Drag(Point start, Point end)
            {
                window.MouseMove(start, RawInputModifiers.None);
                window.MouseDown(start, MouseButton.Left, RawInputModifiers.None);
                window.MouseMove(end, RawInputModifiers.LeftMouseButton);
                window.MouseUp(end, MouseButton.Left, RawInputModifiers.None);
                window.UpdateLayout();
            }

            Drag(Screen(90, 70), Screen(120, 90));
            var moved = drawing.Bounds(drawing.Selected!);
            Assert.AreEqual(80d, moved.X, 1);
            Assert.AreEqual(60d, moved.Y, 1);
            Drag(Screen(moved.Right, moved.Bottom), Screen(moved.Right + 20, moved.Bottom + 15));
            var resized = drawing.Bounds(drawing.Selected!);
            Assert.AreEqual(120d, resized.Width, 1);
            Assert.AreEqual(95d, resized.Height, 1);
            Assert.AreEqual(2, changed.Count);
            var commands = editor.Content.Children.OfType<WrapPanel>().Single();
            var undo = commands.Children.OfType<Button>().Single(b => b.Content as string == "Undo");
            undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.AreEqual(moved, drawing.Bounds(drawing.Selected!));
            undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.AreEqual(source, changed[^1]);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [TestMethod]
    public void SlideMoves_ResolveTheDestinationAfterRemovingTheActiveSlide()
    {
        string[] ids = ["one", "two", "three", "four"];
        Assert.AreEqual("one", ArtifactWindow.InsertBefore(ids, 3, 0));
        Assert.AreEqual("four", ArtifactWindow.InsertBefore(ids, 0, 2));
        Assert.AreEqual("two", ArtifactWindow.InsertBefore(ids, 2, 1));
        Assert.IsNull(ArtifactWindow.InsertBefore(ids, 1, 3));
        Assert.ThrowsExactly<ArgumentException>(() => ArtifactWindow.InsertBefore(ids, 1, 1));
        Assert.AreEqual("# Visible\nEnd", ArtifactPreview.SlideBody("# Visible\n:::: notes\nprivate\n:::\nstill private\n::::\nEnd"));
    }

    [TestMethod]
    public async Task Presentation_UsesOnlyTheFrozenAudienceSlidesAndNeverSpeakerNotes()
    {
        var root = Directory.CreateTempSubdirectory("alta-native-show-");
        try
        {
            const string epoch = "slides";
            var settings = new CatalogOptions { GlobalRoot = root.CreateSubdirectory("catalog").FullName };
            var projects = new ProjectCatalog(settings);
            var project = await projects.UpsertFromPathAsync(root.CreateSubdirectory("project").FullName);
            var views = new DesktopArtifactViews(() => new byte[ArtifactOriginSecret.Length]);
            var places = new ArtifactPlaces(projects, settings);
            var service = new ArtifactService(new ArtifactServiceOptions { Types = static () => [new(SlidesArtifactType.Contribution, SlidesPlugin.Id)] });
            var rpc = new ArtifactsService(service, places, views, epoch);
            var folder = Path.Combine(project.ProjectPath, "artifacts", "deck");
            await service.CreateAsync(new ArtifactCreateRequest { Folder = folder, Type = "slides", Title = "Demo" }, default);
            var view = (await rpc.OpenAsync(new(epoch, folder), default)).View!;
            async Task<ArtifactOperationOutcome> EditAsync(string operation, JsonObject input)
            {
                var result = await ArtifactWindow.ApplyAsync(service, places, view, operation, input);
                view = view with { Revision = result.Revision };
                return result;
            }

            var deck = await EditAsync("get-deck", new());
            var first = deck.Output!.Value.GetProperty("slides")[0].GetProperty("id").GetString()!;
            var inserted = await EditAsync("insert-slide", new() { ["after"] = first, ["title"] = "Excluded slide" });
            var hidden = inserted.Output!.Value.GetProperty("slideId").GetString()!;
            await EditAsync("set-slide", new() { ["id"] = hidden, ["skip"] = true });
            await EditAsync("set-notes", new() { ["slideId"] = first, ["markdown"] = "Presenter-private-581" });
            var show = rpc.PresentStart(new(epoch, view.Token));
            Assert.AreEqual("ok", show.Status, show.Error);
            var snapshot = views.FindAudienceSnapshot(show.ShowId)!;
            var pages = AudiencePage.Freeze(snapshot, show);
            Assert.IsFalse(pages.Any(p => p.Id == hidden));
            Assert.IsTrue(show.Slides!.Any(s => s.NotesMarkdown?.Contains("Presenter-private-581", StringComparison.Ordinal) == true));
            var page = pages.First(p => p.Id == first);
            Assert.IsNotNull(page.Html);
            Assert.IsTrue(page.ReadBlocks().Count > 0);
            Assert.IsFalse(System.Text.Encoding.UTF8.GetString(page.Html).Contains("Presenter-private-581", StringComparison.Ordinal));
            Assert.ThrowsExactly<InvalidOperationException>(() => AudiencePage.Freeze(snapshot, show with { FrozenRevision = "stale" }));
            await rpc.PresentStopAsync(new(epoch, show.ShowId!));
            Assert.IsNull(views.FindAudienceSnapshot(show.ShowId));
            rpc.Close(new(epoch, view.Token));
        }
        finally { root.Delete(true); }
    }
}
