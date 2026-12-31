using System.Text;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using CodeAlta.Desktop.Artifacts;
using CodeAlta.Desktop.Native;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Tests;

[TestClass]
[DoNotParallelize]
public sealed class NativeArtifactStudioTests
{
    [TestMethod]
    public void Points_MoveAndResizeWithinTheOriginalViewBox_WithoutChangingUnsupportedArt()
    {
        const string source = """
            <svg viewBox="-20 20 100 100">
              <g transform="translate(30 20)"><text>Grouped</text></g>
              <text><tspan>Nested</tspan></text>
              <polygon points="8%,0 10,20 30,12"/>
              <polyline points="0,20 10,40 20,30" stroke="#996600"/>
              <line x1="25" y1="30" x2="5" y2="10"/>
            </svg>
            """;
        var drawing = new SvgDrawing(source, 0, source.Length);
        Assert.AreEqual(2, drawing.Layers.Count);
        Assert.AreEqual(new Rect(25, -10, 20, 20), drawing.Bounds(drawing.Selected!));
        Assert.IsTrue(drawing.SetBounds(new Rect(10, 0, 60, 10)));
        Assert.AreEqual("50", drawing.Selected!.Attribute("x1")!.Value);
        Assert.AreEqual("-10", drawing.Selected!.Attribute("x2")!.Value);
        drawing.Select(0);
        Assert.IsTrue(drawing.SetBounds(new Rect(40, 20, 60, 30)));
        Assert.AreEqual("20,40 50,70 80,55", drawing.Selected!.Attribute("points")!.Value);
        var before = drawing.Source;
        Assert.ThrowsExactly<InvalidOperationException>(() => drawing.ApplyProperties(new Dictionary<string, string>
        {
            ["stroke"] = "#00ff88", ["opacity"] = "1.1",
        }));
        Assert.AreEqual(before, drawing.Source);
        Assert.AreEqual("#996600", drawing.Selected!.Attribute("stroke")!.Value);
        Assert.ThrowsExactly<InvalidOperationException>(() => drawing.ApplyProperties(new Dictionary<string, string> { ["points"] = "1,8 3,NaN" }));
        Assert.IsTrue(drawing.Add("polygon"));
        Assert.IsTrue(drawing.Duplicate());
        Assert.IsTrue(drawing.ApplyProperties(new Dictionary<string, string> { ["stroke"] = "#00ff88", ["opacity"] = "0.5" }));
        Assert.AreEqual(4, drawing.Layers.Count);
        StringAssert.Contains(drawing.Source, "8%,0 10,20 30,12");
        StringAssert.Contains(drawing.Source, "translate(30 20)");
        while (drawing.CanUndo) Assert.IsTrue(drawing.Step(-1));
        Assert.AreEqual(source, drawing.Source);
    }

    [TestMethod]
    public void TextAndProperties_AreEscapedAndCannotAddMarkupOrExternalPaint()
    {
        const string source = "<svg></svg>";
        var drawing = new SvgDrawing(source, 0, source.Length);
        Assert.IsTrue(drawing.Add("text"));
        const string label = "A&B <script>1</script>";
        Assert.IsTrue(drawing.ApplyProperties(new Dictionary<string, string>
        {
            ["text"] = label, ["font-size"] = "33", ["x"] = "-7.25", ["y"] = "180",
        }));
        Assert.AreEqual(label, XElement.Parse(drawing.Source).Element("text")!.Value);
        Assert.IsFalse(drawing.Source.Contains("<script>", StringComparison.Ordinal));
        var lastGood = drawing.Source;
        foreach (var (name, value) in new[] { ("stroke", "url(https://example.invalid/paint)"), ("onclick", "bad"), ("x", "Infinity"), ("font-size", "0") })
            Assert.ThrowsExactly<InvalidOperationException>(() => drawing.ApplyProperties(new Dictionary<string, string> { [name] = value }));
        Assert.AreEqual(lastGood, drawing.Source);
        Assert.IsTrue(drawing.Add("line"));
        Assert.IsTrue(drawing.Add("rect"));
        Assert.IsTrue(drawing.ApplyProperties(new Dictionary<string, string> { ["rx"] = "5", ["ry"] = "3", ["stroke-width"] = "2" }));
        Assert.IsTrue(drawing.Step(-1));
        Assert.IsNull(drawing.Selected!.Attribute("rx"));
    }

    [TestMethod]
    public Task Inspector_AppliesAPropertyBatchAsOneVisualEdit() => NativeUiTest.RunAsync(() =>
    {
        const string source = """<svg viewBox="0 0 640 360"><polygon points="0,0 40,0 20,40"/></svg>""";
        var drawing = new SvgDrawing(source, 0, source.Length);
        var changes = new List<string>();
        var editor = new SvgEditor(drawing, changes.Add);
        var window = new Window { Width = 680, Height = 940, Content = editor.Content };
        window.Show();
        try
        {
            Click(window, "+ Text");
            editor.Content.Children.OfType<Expander>().Single().IsExpanded = true;
            window.UpdateLayout();
            TextBox Property(string name) => window.GetVisualDescendants().OfType<TextBox>().Single(box => AutomationProperties.GetName(box) == name);
            Property("Label").Text = "Sample & label";
            Property("Font size").Text = "44";
            Property("Opacity (0–1)").Text = "0.75";
            Click(window, "Apply properties");
            Assert.AreEqual(2, changes.Count);
            StringAssert.Contains(changes[1], "Sample &amp; label");
            Assert.AreEqual("44", drawing.Selected!.Attribute("font-size")!.Value);
            Click(window, "Undo");
            Assert.AreEqual(changes[0], changes[2]);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [TestMethod]
    public Task Presenter_ControlsSlidesAndBuildsAndKeepsNotesOffTheAudienceWindow() => NativeUiTest.RunAsync(() =>
    {
        var snapshot = new DesktopAudienceSnapshot("id", "view", "unused", "origin", "rev", 0,
            new Dictionary<string, string>(), new Dictionary<string, (byte[], string)>());
        var first = Encoding.UTF8.GetBytes("""<section class="slide-root" data-slide-id="one"><h1>Title</h1><div data-step="1"><p>Details</p></div></section>""");
        AudiencePage[] pages = [new("one", "First", false, 1.6, first), new("two", "Second", false, 1.6, null)];
        var slides = pages.Select(p => new ArtifactPresentSpeakerSlideDto(p.Id, p.Title, 0, "private-" + p.Id, "none", null, 1600, 1000, "dark")).ToArray();
        Assert.AreEqual("1:01:09", SlidePresenter.Elapsed(TimeSpan.FromSeconds(3669)));
        Assert.AreEqual("05:10", SlidePresenter.Elapsed(TimeSpan.FromSeconds(310)));
        Assert.AreEqual(1, pages[0].ReadBlocks()[1].Step);
        var speaker = new SlidePresenter(pages, snapshot, slides, "one");
        speaker.Show();
        try
        {
            static bool HasNotes(Window window) => window.GetVisualDescendants().OfType<TextBlock>()
                .Any(block => block.Text?.Contains("private-", StringComparison.Ordinal) == true);
            Assert.IsFalse(HasNotes(speaker));
            Click(speaker, "Open audience");
            var stage = speaker.OwnedWindows.OfType<SlidePresentation>().Single();
            speaker.GetVisualDescendants().OfType<CheckBox>().Single().IsChecked = true;
            speaker.UpdateLayout();
            Assert.IsTrue(HasNotes(speaker));
            Assert.IsFalse(HasNotes(stage));
            Click(speaker, "Next");
            Assert.AreEqual(0, stage.Page);
            Click(speaker, "Next");
            Assert.AreEqual(1, stage.Page);
            Click(speaker, "Blackout");
            Assert.IsTrue(stage.Blackout);
            Click(speaker, "Restore");
            Assert.IsFalse(stage.Blackout);
            Assert.IsFalse(HasNotes(stage));
            Click(speaker, "Close audience");
            speaker.UpdateLayout();
            Assert.IsFalse(HasNotes(speaker));
            Assert.IsFalse(stage.IsVisible);
        }
        finally { speaker.Close(); }
        return Task.CompletedTask;
    });

    private static void Click(Window window, string name)
    {
        window.UpdateLayout();
        window.GetVisualDescendants().OfType<Button>().Single(button => button.Content as string == name)
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }
}
