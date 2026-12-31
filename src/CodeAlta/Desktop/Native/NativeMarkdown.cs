using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace CodeAlta.Desktop.Native;

/// <summary>Render locally, without evaluating markup, following links or fetching remote images.</summary>
internal static class NativeMarkdown
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().DisableHtml().Build();

    internal static Control Render(string markdown)
    {
        var result = new StackPanel { Spacing = 7 };
        foreach (var block in Markdown.Parse(markdown, Pipeline))
        {
            switch (block)
            {
                case CodeBlock code:
                    result.Children.Add(new Border
                    {
                        Background = Brush.Parse("#15171C"), Padding = new Thickness(11), CornerRadius = new CornerRadius(5),
                        Child = new SelectableTextBlock
                        {
                            Text = code.Lines.ToString(), TextWrapping = TextWrapping.Wrap,
                            FontFamily = new FontFamily("Cascadia Mono,Consolas,Menlo,DejaVu Sans Mono,monospace"),
                        },
                    });
                    break;
                case LeafBlock { Inline: { } inline }:
                    var text = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap, LineHeight = 22, FontSize = 14 };
                    if (block is HeadingBlock) { text.FontWeight = FontWeight.SemiBold; text.FontSize = 16; }
                    Append(text.Inlines!, inline);
                    result.Children.Add(text);
                    break;
                default:
                    result.Children.Add(new SelectableTextBlock { Text = markdown[block.Span.Start..(block.Span.End + 1)], TextWrapping = TextWrapping.Wrap, LineHeight = 22 });
                    break;
            }
        }
        return result;
    }

    private static void Append(InlineCollection target, ContainerInline container)
    {
        foreach (var inline in container)
        {
            switch (inline)
            {
                case LiteralInline literal:
                    target.Add(new Run(literal.Content.ToString()));
                    break;
                case CodeInline code:
                    target.Add(new Run(code.Content) { Foreground = Brush.Parse("#FFCB8E"), FontFamily = new FontFamily("Consolas,Menlo,DejaVu Sans Mono,monospace") });
                    break;
                case LineBreakInline:
                    target.Add(new LineBreak());
                    break;
                case ContainerInline nested:
                    var span = new Span();
                    if (nested is EmphasisInline emphasis)
                    {
                        if (emphasis.DelimiterCount > 1) span.FontWeight = FontWeight.Bold;
                        else span.FontStyle = FontStyle.Italic;
                    }
                    Append(span.Inlines, nested);
                    target.Add(span);
                    if (nested is LinkInline link) target.Add(new Run($" ({link.Url})"));
                    break;
                default:
                    target.Add(new Run(inline.ToString() ?? ""));
                    break;
            }
        }
    }
}
