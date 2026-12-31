using System.Xml;
using AngleSharp.Html.Parser;
using Avalonia;
using Avalonia.Controls;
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

    internal static Control Render(string key, string text, bool slide, Action<string>? change, bool light = false)
    {
        if (text.Length > 65536) return Label("Live previews are limited to 64 KiB. Save and open in the browser to see the full artifact.");
        if (slide)
        {
            var content = new StackPanel { Spacing = 18 };
            var title = Label("SLIDE", 12);
            var body = NativeMarkdown.Render(SlideBody(text));
            if (light && body is StackPanel blocksOfText)
            {
                title.Foreground = Brushes.Black;
                foreach (var block in blocksOfText.Children.OfType<TextBlock>()) block.Foreground = Brushes.Black;
            }
            content.Children.Add(title);
            content.Children.Add(body);
            return new Viewbox
            {
                Stretch = Stretch.Uniform,
                Child = new Border
                {
                    Background = new SolidColorBrush(Color.Parse(light ? "#FAF9F5" : "#18233D")), Width = 560, MinHeight = 315,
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
            try { blocks.Children.Add(new SvgEditor(new SvgDrawing(text, start, end + 6), change).Content); }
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
        var notesFence = 0;
        foreach (var line in source.ReplaceLineEndings("\n").Split('\n'))
        {
            var trimmed = line.Trim();
            var fence = trimmed.Length - trimmed.TrimStart(':').Length;
            if (notesFence > 0)
            {
                if (fence >= notesFence && fence == trimmed.Length) notesFence = 0;
                continue;
            }
            if (fence >= 3 && trimmed[fence..].TrimStart().StartsWith("notes", StringComparison.OrdinalIgnoreCase)) notesFence = fence;
            if (fence >= 3 || trimmed.StartsWith("<!--", StringComparison.Ordinal)) continue;
            lines.Add(line);
        }
        return string.Join('\n', lines);
    }
}
