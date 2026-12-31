using System.Globalization;
using System.Text;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using HorizontalAlignment = Avalonia.Layout.HorizontalAlignment;
using Avalonia.Media;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Desktop.Native;

/// <summary>A bounded, local projection of a plugin fragment. Only explicit canvas actions leave this control.</summary>
internal sealed class CanvasFragment
{
    private const int MaximumField = 65_536;
    private const int MaximumNames = 128;
    private readonly string _radioScope = Guid.NewGuid().ToString("N");
    private readonly List<(string Name, Func<string?> Read)> _fields = [];
    private readonly Action<string, string?, Dictionary<string, string>>? _invoke;

    private CanvasFragment(Action<string, string?, Dictionary<string, string>>? invoke) => _invoke = invoke;

    internal static Control Render(string html, bool actions, Action<string, string?, Dictionary<string, string>> invoke)
    {
        const string tooLarge = "This canvas exceeds the native viewer’s size or nesting limit.";
        if (html.Length > 256 * 1024 || html.Count(c => c == '<') > 2048) return Label(tooLarge);
        // No browsing context, resource loader, CSS, scripts or HTML serialization.
        using var document = new HtmlParser().ParseDocument(html);
        var remaining = 2048;
        if (document.Body is not { } body || !Fits(body, 0)) return Label(tooLarge);
        var renderer = new CanvasFragment(actions ? invoke : null);
        var panel = renderer.Children(body, false);
        return panel.Children.Count == 0 ? Label("This canvas has no supported content.") : panel;

        bool Fits(INode node, int depth)
        {
            if (depth > 24 || --remaining < 0) return false;
            foreach (var child in node.ChildNodes)
                if (!Fits(child, depth + 1)) return false;
            return true;
        }
    }

    private static bool Allowed(IElement node) => node.NamespaceUri == "http://www.w3.org/1999/xhtml" &&
        !node.HasAttribute("hidden") && node.GetAttribute("aria-hidden") != "true" && !node.HasAttribute(PluginHtml.CommandAttribute) &&
        node.LocalName is "p" or "br" or "hr" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6" or "blockquote" or "pre" or "code"
            or "ul" or "ol" or "li" or "dl" or "dt" or "dd" or "strong" or "em" or "s" or "del" or "b" or "i" or "u" or "sub" or "sup"
            or "kbd" or "samp" or "var" or "small" or "mark" or "abbr" or "a" or "span" or "div" or "section" or "header" or "footer"
            or "table" or "caption" or "thead" or "tbody" or "tfoot" or "tr" or "th" or "td" or "details" or "summary"
            or "button" or "input" or "select" or "option" or "optgroup" or "textarea" or "label" or "fieldset" or "legend" or "progress" or "meter";

    private static string? Name(string? value) =>
        value is { Length: > 0 and <= 64 } && char.IsAsciiLetter(value[0]) &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or ':' or '-') ? value : null;

    private static string? Attribute(IElement element, string key, int limit) =>
        element.GetAttribute(key) is { } value && value.Length <= limit ? value : null;

    // TextContent would also include text from unsupported descendants such as scripts.
    private static string Plain(IElement element)
    {
        var result = new StringBuilder();
        Append(element);
        return result.ToString().Trim();

        void Append(IElement parent)
        {
            foreach (var child in parent.ChildNodes)
            {
                if (child is IText text) result.Append(text.Data);
                else if (child is IElement node && Allowed(node))
                {
                    if (node.LocalName == "br") result.AppendLine();
                    else if (node.LocalName is not ("input" or "select" or "textarea")) Append(node);
                }
            }
        }
    }

    private StackPanel Children(IElement parent, bool disabled)
    {
        var panel = new StackPanel { Spacing = 7 };
        foreach (var child in parent.ChildNodes)
        {
            if (child is IText text && !string.IsNullOrWhiteSpace(text.Data)) panel.Children.Add(Label(text.Data.Trim()));
            else if (child is IElement element && Allowed(element) && Build(element, disabled) is { } control)
                panel.Children.Add(control);
        }
        return panel;
    }

    private Control? Build(IElement element, bool disabled)
    {
        var tag = element.LocalName;
        disabled |= element.HasAttribute("disabled");
        var action = !disabled && _invoke is not null ? Name(element.GetAttribute(PluginHtml.ActionAttribute)) : null;
        var value = Attribute(element, "data-alta-value", 4096);
        Action? activate = action is null ? null : () => _invoke!(action, value, Collect());

        if (tag is "input" or "textarea" or "select") return Field(element, disabled, activate);
        if (tag == "button" || action is not null)
        {
            var caption = Plain(element);
            if (caption.Length == 0) caption = Attribute(element, "aria-label", 256) ?? action ?? "";
            if (caption.Length == 0) return null;
            var button = new Button { Content = Label(caption), IsEnabled = activate is not null };
            if (element.ClassList.Contains(PluginHtml.PrimaryClass)) button.Classes.Add("accent");
            if (activate is not null) button.Click += (_, _) => activate();
            return button;
        }
        if (tag is "br" or "hr") return new Border { Height = 1, Background = tag == "hr" ? Brushes.Gray : null };
        if (tag is "progress" or "meter")
        {
            static double Read(IElement node, string key, double fallback) =>
                double.TryParse(node.GetAttribute(key), NumberStyles.Number, CultureInfo.InvariantCulture, out var number)
                    && double.IsFinite(number) ? Math.Clamp(number, -1e9, 1e9) : fallback;
            var min = Read(element, "min", 0);
            var max = Read(element, "max", 1);
            return new ProgressBar
            {
                Value = max > min ? Math.Clamp((Read(element, "value", min) - min) / (max - min), 0, 1) * 100 : 0,
                Height = 7,
            };
        }

        if (element.ClassList.Contains(PluginHtml.MarkdownClass))
        {
            var markdown = Plain(element);
            return markdown.Length <= 16384 && markdown.Count(c => c == '\n') <= 128 ? NativeMarkdown.Render(markdown) : Label(markdown);
        }
        if (element.ClassList.Contains(PluginHtml.ChartClass))
            return Label(Attribute(element, "data-label", 256) ?? "Chart preview unavailable.");

        if (tag == "label" && element.Children is { Length: 1 } children && children[0] is { LocalName: "input" } input &&
            Allowed(input) && input.GetAttribute("type") is "radio" or "checkbox" && Build(input, disabled) is ToggleButton toggle)
        {
            toggle.Content = Label(Plain(element));
            return toggle;
        }
        // Keep inline runs together, but retain nested fields, buttons and actions as separate controls.
        if (tag is "h1" or "h2" or "h3" or "h4" or "h5" or "h6" or "p" or "strong" or "b" or "i" or "em" or "pre" or "code"
            or "a" or "span" or "li" or "th" or "summary" or "legend" or "blockquote" &&
            element.QuerySelector("input,textarea,select,button,[data-alta-action]") is null)
        {
            var text = Plain(element);
            if (text.Length == 0) return null;
            var label = Label(tag == "li" ? "•  " + text : text);
            label.FontSize = tag switch { "h1" => 22, "h2" => 19, "h3" => 17, _ => 14 };
            if (tag is "strong" or "b" or "th" or "legend" or "summary" || tag.StartsWith('h')) label.FontWeight = FontWeight.SemiBold;
            if (tag is "em" or "i") label.FontStyle = FontStyle.Italic;
            if (tag is "code" or "pre") label.FontFamily = new FontFamily("Consolas,Menlo,DejaVu Sans Mono,monospace");
            if (element.ClassList.Contains(PluginHtml.MutedClass)) label.Classes.Add("muted");
            return label;
        }

        var panel = Children(element, disabled);
        if (panel.Children.Count == 0) return null;
        if (tag == "tr" || element.ClassList.Contains(PluginHtml.RowClass))
        {
            if (panel.Children.Count is > 1 and <= 10)
            {
                var row = new Grid { ColumnSpacing = 10 };
                var cells = panel.Children.ToArray();
                panel.Children.Clear();
                foreach (var cell in cells)
                {
                    Grid.SetColumn(cell, row.ColumnDefinitions.Count);
                    row.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
                    row.Children.Add(cell);
                }
                return row;
            }
        }
        if (tag == "fieldset" || element.ClassList.Contains(PluginHtml.CardClass) || element.ClassList.Contains(PluginHtml.CalloutClass))
            return new Border { Child = panel, Padding = new Thickness(12), Classes = { "panel" } };
        return panel;
    }

    private Control? Field(IElement node, bool disabled, Action? activate)
    {
        var name = Name(node.GetAttribute("name"));
        var type = node.LocalName == "input" ? (node.GetAttribute("type") ?? "text").ToLowerInvariant() : node.LocalName;
        var value = Attribute(node, "value", MaximumField);
        var label = Attribute(node, "aria-label", 256) ?? name ?? "";
        Control control;
        Func<string?> read;
        switch (type)
        {
            case "checkbox":
            case "radio":
                var radio = type == "radio";
                ToggleButton toggle = radio ? new RadioButton { GroupName = _radioScope + (name ?? Guid.NewGuid().ToString("N")) } : new CheckBox();
                toggle.Content = Label(label);
                toggle.IsChecked = node.HasAttribute("checked");
                if (activate is not null) toggle.Click += (_, _) => activate();
                read = () => radio ? toggle.IsChecked == true ? value ?? "on" : null : toggle.IsChecked == true ? "true" : "false";
                control = toggle;
                break;
            case "select":
                var options = Choices(node).ToArray();
                if (node.HasAttribute("multiple"))
                {
                    var list = new ListBox { ItemsSource = options, MaxHeight = 180, SelectionMode = SelectionMode.Multiple | SelectionMode.Toggle };
                    foreach (var option in options.Where(option => option.Selected)) list.SelectedItems!.Add(option);
                    read = () => string.Join(",", options.Where(option => list.SelectedItems!.Contains(option)).Select(option => option.Value));
                    if (activate is not null) list.SelectionChanged += (_, _) => activate();
                    control = list;
                }
                else
                {
                    var combo = new ComboBox
                    {
                        ItemsSource = options, HorizontalAlignment = HorizontalAlignment.Stretch,
                        SelectedItem = options.LastOrDefault(option => option.Selected) ?? options.FirstOrDefault(),
                    };
                    read = () => (combo.SelectedItem as Choice)?.Value ?? "";
                    if (activate is not null) combo.SelectionChanged += (_, _) => activate();
                    control = combo;
                }
                break;
            case "text" or "search" or "email" or "url" or "number" or "date" or "time" or "range" or "color" or "textarea":
                var multiline = type == "textarea";
                var limit = int.TryParse(node.GetAttribute("maxlength"), out var length) && length > 0 ? Math.Min(length, MaximumField) : MaximumField;
                var box = new TextBox
                {
                    Text = Limit(multiline ? node.TextContent : value ?? "", limit), MaxLength = limit,
                    PlaceholderText = Attribute(node, "placeholder", 256), IsReadOnly = node.HasAttribute("readonly") || _invoke is null,
                    AcceptsReturn = multiline, TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
                    MinHeight = multiline ? 92 : 32, MaxHeight = multiline ? 250 : 56,
                };
                if (!multiline && activate is not null) box.KeyDown += (_, e) =>
                {
                    if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None) return;
                    e.Handled = true;
                    activate();
                };
                read = () => box.Text ?? "";
                control = box;
                break;
            default:
                return null; // Includes password, hidden, file, submit and unsupported input types.
        }
        control.IsEnabled = !disabled && _invoke is not null;
        if (label.Length > 0) AutomationProperties.SetName(control, label);
        if (name is not null && !disabled) _fields.Add((name, read));
        return control;
    }

    private sealed class Choice(string label, string value, bool selected)
    {
        internal string Value => value;
        internal bool Selected => selected;
        public override string ToString() => label;
    }

    private static IEnumerable<Choice> Choices(IElement node)
    {
        foreach (var option in node.Children)
        {
            if (!Allowed(option) || option.HasAttribute("disabled")) continue;
            if (option.LocalName == "optgroup")
                foreach (var item in Choices(option)) yield return item;
            if (option.LocalName != "option") continue;
            var text = Plain(option);
            yield return new(Attribute(option, "label", 256) ?? text, Attribute(option, "value", MaximumField) ?? text, option.HasAttribute("selected"));
        }
    }

    private Dictionary<string, string> Collect()
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, read) in _fields)
        {
            if (values.Count >= MaximumNames && !values.ContainsKey(name)) continue;
            if (read() is { } value) values[name] = Limit(value, MaximumField);
            else values.TryAdd(name, "");
        }
        return values;
    }

    private static string Limit(string text, int limit) => text.Length <= limit ? text : text[..limit];
    private static TextBlock Label(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };
}
