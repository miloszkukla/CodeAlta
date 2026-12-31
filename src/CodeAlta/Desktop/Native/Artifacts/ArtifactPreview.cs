using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using AngleSharp.Html.Parser;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;

namespace CodeAlta.Desktop.Native;

/// <summary>Local approximations only. No scripts, network, external resources, or embedded web content.</summary>
internal static class ArtifactPreview
{
    internal const string GraphicTemplate = """
        <!doctype html>
        <meta charset="utf-8">
        <title>Graphic</title>
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 720 440">
          <rect x="0" y="0" width="720" height="440" fill="#19233c"/>
          <rect x="245" y="98" width="250" height="244" fill="#90adff"/>
          <circle cx="248" cy="214" r="95" fill="#f3b7a5"/>
          <circle cx="490" cy="273" r="62" fill="#83d8c6"/>
        </svg>
        """;

    internal static Control Render(string key, string text, bool slide, Action<string>? change)
    {
        if (text.Length > 65536) return Label("Live previews are limited to 64 KiB. Save and open in the browser to see the full artifact.");
        if (slide)
        {
            var content = new StackPanel { Spacing = 18 };
            content.Children.Add(Label("SLIDE", 12));
            content.Children.Add(NativeMarkdown.Render(SlideBody(text)));
            return new Viewbox
            {
                Stretch = Stretch.Uniform,
                Child = new Border
                {
                    Background = new SolidColorBrush(Color.Parse("#18233D")), Width = 560, MinHeight = 315,
                    Padding = new Thickness(38), Child = content,
                },
            };
        }

        var ext = System.IO.Path.GetExtension(key).ToLowerInvariant();
        if (ext is ".md" or ".markdown") return NativeMarkdown.Render(text);
        if (ext is not (".htm" or ".html" or ".svg")) return Label("Edit this source and open the saved artifact in the browser.");
        var blocks = new StackPanel { Spacing = 10 };
        var start = text.IndexOf("<svg", StringComparison.Ordinal);
        var end = text.IndexOf("</svg>", StringComparison.Ordinal);
        if (start >= 0 && end > start)
        {
            try { blocks.Children.Add(Graphic(text, start, end + 6, change)); }
            catch (XmlException) { blocks.Children.Add(Label("Check the SVG markup to enable the drawing preview.")); }
        }
        if (ext != ".svg")
        {
            using var document = new HtmlParser().ParseDocument(text);
            foreach (var tag in document.QuerySelectorAll("script,style,template,noscript,svg")) tag.Remove();
            foreach (var item in document.QuerySelectorAll("h1,h2,h3,h4,h5,h6,p,li,blockquote,pre,figcaption").Take(120))
            {
                var size = item.LocalName switch { "h1" => 28, "h2" => 22, "h3" => 18, _ => 14 };
                blocks.Children.Add(Label((item.LocalName == "li" ? "•  " : "") + item.TextContent.Trim(), size));
            }
            if (blocks.Children.Count == 0) blocks.Children.Add(Label(document.Body?.TextContent.Trim() ?? ""));
        }
        return blocks;
    }

    private static TextBlock Label(string text, int size = 14) => new()
    {
        Text = text, FontSize = size, FontWeight = size > 15 ? FontWeight.SemiBold : FontWeight.Normal, TextWrapping = TextWrapping.Wrap,
    };

    internal static string SlideBody(string source)
    {
        var lines = new List<string>();
        var inNotes = false;
        foreach (var line in source.ReplaceLineEndings("\n").Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("::: notes", StringComparison.Ordinal)) inNotes = true;
            if (trimmed == ":::") inNotes = false;
            if (inNotes || trimmed.StartsWith(":::", StringComparison.Ordinal) || trimmed.StartsWith("<!--", StringComparison.Ordinal)) continue;
            lines.Add(line);
        }
        return string.Join('\n', lines);
    }

    private static double Number(string? value, double fallback = 0) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number)
            ? Math.Clamp(number, -10000, 10000) : fallback;

    private static Control Graphic(string source, int start, int end, Action<string>? change)
    {
        using var reader = XmlReader.Create(new StringReader(source[start..end]), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        var root = XElement.Load(reader, LoadOptions.PreserveWhitespace);
        var view = root.Attribute("viewBox")?.Value.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries);
        double width = view is { Length: 4 } ? Number(view[2], 720) : Number(root.Attribute("width")?.Value, 720);
        double height = view is { Length: 4 } ? Number(view[3], 440) : Number(root.Attribute("height")?.Value, 440);
        var canvas = new Canvas { Width = Math.Max(1, width), Height = Math.Max(1, height), ClipToBounds = true, Background = Brushes.White };
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new Viewbox { Stretch = Stretch.Uniform, MaxHeight = 480, Child = canvas });
        var shapes = root.Elements().Where(e => e.Name.LocalName is "rect" or "circle" or "ellipse").Take(180).ToList();
        if (shapes.Count == 0) panel.Children.Add(Label("The drawing preview supports rectangles, circles and ellipses."));
        var picker = new ComboBox { Width = 118, ItemsSource = shapes.Select((s, i) => $"{i + 1}  {s.Name.LocalName}").ToArray() };
        var fill = new TextBox { Width = 92, PlaceholderText = "#RRGGBB" };
        void Update() => change?.Invoke(source[..start] + root.ToString(SaveOptions.DisableFormatting) + source[end..]);
        foreach (var shape in shapes)
        {
            var rectangle = shape.Name.LocalName == "rect";
            var x = rectangle ? "x" : "cx";
            var y = rectangle ? "y" : "cy";
            var rx = rectangle ? 0 : Number(shape.Attribute("rx")?.Value, Number(shape.Attribute("r")?.Value));
            var ry = rectangle ? 0 : Number(shape.Attribute("ry")?.Value, Number(shape.Attribute("r")?.Value));
            var left = Number(shape.Attribute(x)?.Value) - rx;
            var top = Number(shape.Attribute(y)?.Value) - ry;
            Shape drawing = rectangle ? new Rectangle() : new Ellipse();
            drawing.Width = Math.Max(0, rectangle ? Number(shape.Attribute("width")?.Value) : rx * 2);
            drawing.Height = Math.Max(0, rectangle ? Number(shape.Attribute("height")?.Value) : ry * 2);
            drawing.Fill = Color.TryParse(shape.Attribute("fill")?.Value ?? "black", out var color) ? new SolidColorBrush(color) : Brushes.Transparent;
            Canvas.SetLeft(drawing, left);
            Canvas.SetTop(drawing, top);
            canvas.Children.Add(drawing);
            if (change is null) continue;
            Point? origin = null;
            drawing.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(canvas).Properties.IsLeftButtonPressed) return;
                picker.SelectedIndex = shapes.IndexOf(shape);
                origin = e.GetPosition(canvas);
                e.Pointer.Capture(drawing);
                e.Handled = true;
            };
            drawing.PointerMoved += (_, e) =>
            {
                if (origin is not { } point) return;
                var delta = e.GetPosition(canvas) - point;
                Canvas.SetLeft(drawing, left + delta.X);
                Canvas.SetTop(drawing, top + delta.Y);
            };
            drawing.PointerReleased += (_, e) =>
            {
                if (!origin.HasValue) return;
                origin = null;
                e.Pointer.Capture(null);
                if (Canvas.GetLeft(drawing) == left && Canvas.GetTop(drawing) == top) return;
                shape.SetAttributeValue(x, Math.Round(Canvas.GetLeft(drawing) + rx, 1));
                shape.SetAttributeValue(y, Math.Round(Canvas.GetTop(drawing) + ry, 1));
                Update();
            };
            drawing.PointerCaptureLost += (_, _) =>
            {
                if (!origin.HasValue) return;
                origin = null;
                Canvas.SetLeft(drawing, left);
                Canvas.SetTop(drawing, top);
            };
        }
        if (change is null) return panel;
        picker.SelectionChanged += (_, _) =>
        {
            if (picker.SelectedIndex >= 0) fill.Text = shapes[picker.SelectedIndex].Attribute("fill")?.Value;
        };
        picker.SelectedIndex = shapes.Count - 1;
        var apply = new Button { Content = "Set fill" };
        apply.Click += (_, _) =>
        {
            if (picker.SelectedIndex < 0 || fill.Text is not { Length: 7 } hex || !hex.StartsWith('#') || !Color.TryParse(hex, out _))
            {
                fill.Focus();
                fill.SelectAll();
                return;
            }
            shapes[picker.SelectedIndex].SetAttributeValue("fill", hex);
            Update();
        };
        var add = new Button { Content = "+ Circle" };
        add.Click += (_, _) =>
        {
            root.Add(new XElement(root.Name.Namespace + "circle", new XAttribute("cx", width / 2), new XAttribute("cy", height / 2),
                new XAttribute("r", Math.Min(canvas.Width, canvas.Height) / 8), new XAttribute("fill", "#ffcb79")));
            Update();
        };
        panel.Children.Add(Label("Drag a shape to move it. Choose a layer to edit its fill.", 12));
        panel.Children.Add(new WrapPanel { Children = { picker, fill, apply, add } });
        return panel;
    }
}
