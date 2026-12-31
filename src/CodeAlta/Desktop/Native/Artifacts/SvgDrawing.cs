using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Media;

namespace CodeAlta.Desktop.Native;

/// <summary>A bounded, per-preview edit history. The owner discards it whenever the authored source changes.</summary>
internal sealed partial class SvgDrawing
{
    internal const int MaximumShapes = 180;
    private const int HistoryLimit = 32;
    private sealed record State(string Markup, int Selection);
    private readonly List<State> _history = [];
    private readonly string _before;
    private readonly string _after;
    private XElement _root;
    private int _position;

    internal SvgDrawing(string source, int start, int end)
    {
        _before = source[..start];
        _after = source[end..];
        var markup = source[start..end];
        _root = Parse(markup);
        var box = _root.Attribute("viewBox")?.Value.Split([' ', ',', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        View = box is { Length: 4 }
            ? new Rect(Number(box[0]), Number(box[1]), Dimension(box[2], 720), Dimension(box[3], 440))
            : new Rect(0, 0, Dimension(_root.Attribute("width")?.Value, 720), Dimension(_root.Attribute("height")?.Value, 440));
        SelectLast();
        _history.Add(new State(markup, SelectedIndex));
    }

    internal Rect View { get; }
    internal int SelectedIndex { get; private set; }
    internal IReadOnlyList<XElement> Layers { get; private set; } = [];
    internal XElement? Selected => Layers.ElementAtOrDefault(SelectedIndex);
    internal string Source => _before + _history[_position].Markup + _after;
    internal bool CanUndo => _position > 0;
    internal bool CanRedo => _position + 1 < _history.Count;
    internal bool CanAdd => Layers.Count < MaximumShapes;

    private static XElement Parse(string markup)
    {
        using var reader = XmlReader.Create(new StringReader(markup),
            new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 65536 });
        var root = XElement.Load(reader, LoadOptions.PreserveWhitespace);
        if (root.Name.LocalName != "svg") throw new XmlException("Expected an SVG document.");
        return root;
    }

    private void SelectLast()
    {
        Layers = [.. _root.Elements().Where(IsShape).Take(MaximumShapes)];
        SelectedIndex = Layers.Count - 1;
    }

    // Only simple absolute coordinates can be written back without losing transforms or relative units.
    private static bool IsShape(XElement shape)
    {
        if (shape.Attribute("transform") is not null || shape.Name.Namespace != shape.Parent?.Name.Namespace) return false;
        if (shape.Name.LocalName is not ("rect" or "circle" or "ellipse" or "line" or "polygon" or "polyline" or "text")) return false;
        if (shape.Name.LocalName == "text" && (shape.Nodes().Any(n => n is not XText) || shape.Value.Length > 512 ||
            shape.Attribute("rotate") is not null || shape.Attribute("dx") is not null || shape.Attribute("dy") is not null ||
            shape.Attribute("text-anchor")?.Value is not (null or "start"))) return false;
        if (shape.Name.LocalName is "polygon" or "polyline" && ReadPoints(shape) is null) return false;
        foreach (var attribute in shape.Attributes())
        {
            if (attribute.Name.LocalName is not ("x" or "y" or "cx" or "cy" or "r" or "rx" or "ry" or "width" or "height" or "x1" or "x2" or "y1" or "y2" or "font-size")) continue;
            if (!double.IsFinite(Number(attribute.Value, double.NaN))) return false;
        }
        return true;
    }

    private static double Number(string? value, double fallback = 0) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && ValidNumber(number)
            ? number : fallback;

    private static double Dimension(string? value, int fallback) => Math.Clamp(Number(value, fallback), 1, 10000);

    internal Rect Bounds(XElement shape)
    {
        double Read(string name) => Number(shape.Attribute(name)?.Value);
        if (ReadPoints(shape) is { } points)
        {
            var left = points.Min(p => p.X);
            var top = points.Min(p => p.Y);
            return new Rect(left - View.X, top - View.Y, Math.Max(1, points.Max(p => p.X) - left), Math.Max(1, points.Max(p => p.Y) - top));
        }
        if (shape.Name.LocalName == "text")
        {
            var size = SizeOfText(shape);
            return new Rect(Read("x") - View.X, Read("y") - View.Y - size, size * Math.Max(1, shape.Value.Length * .62), size * 1.3);
        }
        if (shape.Name.LocalName == "rect")
            return new Rect(Read("x") - View.X, Read("y") - View.Y, Math.Max(0, Read("width")), Math.Max(0, Read("height")));
        var rx = Math.Max(0, Read(shape.Name.LocalName == "circle" ? "r" : "rx"));
        var ry = Math.Max(0, Read(shape.Name.LocalName == "circle" ? "r" : "ry"));
        return new Rect(Read("cx") - rx - View.X, Read("cy") - ry - View.Y, 2 * rx, 2 * ry);
    }

    internal void Select(int index)
    {
        if (index < 0 || index >= Layers.Count) return;
        SelectedIndex = index;
        _history[_position] = _history[_position] with { Selection = index };
    }

    internal bool SetBounds(Rect bounds)
    {
        if (Selected is not { } shape || bounds.Width <= 0 || bounds.Height <= 0) return false;
        var left = bounds.X + View.X;
        var top = bounds.Y + View.Y;
        if (!new[] { left, top, bounds.Width, bounds.Height }.All(ValidNumber))
        {
            Restore();
            throw new InvalidOperationException("Keep coordinates and sizes within 100,000 units.");
        }
        void Set(string name, double value) => shape.SetAttributeValue(name, Math.Round(value, 3));
        if (ReadPoints(shape) is { } points)
        {
            var old = Bounds(shape);
            var moved = points.Select(p => new Point(
                left + (p.X - View.X - old.X) * bounds.Width / old.Width,
                top + (p.Y - View.Y - old.Y) * bounds.Height / old.Height)).ToArray();
            if (shape.Name.LocalName == "line")
            {
                Set("x1", moved[0].X);
                Set("y1", moved[0].Y);
                Set("x2", moved[1].X);
                Set("y2", moved[1].Y);
            }
            else shape.SetAttributeValue("points", string.Join(" ", moved.Select(p => FormattableString.Invariant($"{p.X:0.###},{p.Y:0.###}"))));
            return Save(SelectedIndex);
        }
        if (shape.Name.LocalName == "text")
        {
            Set("x", left);
            Set("y", top + SizeOfText(shape));
            return Save(SelectedIndex);
        }
        if (shape.Name.LocalName == "rect")
        {
            Set("x", bounds.X + View.X);
            Set("y", bounds.Y + View.Y);
            Set("width", bounds.Width);
            Set("height", bounds.Height);
        }
        else
        {
            Set("cx", bounds.Center.X + View.X);
            Set("cy", bounds.Center.Y + View.Y);
            if (shape.Name.LocalName == "circle") Set("r", bounds.Width / 2);
            else
            {
                Set("rx", bounds.Width / 2);
                Set("ry", bounds.Height / 2);
            }
        }
        return Save(SelectedIndex);
    }

    internal bool SetFill(string? value)
    {
        if (Selected is not { } shape || value is not { Length: 7 } || !value.StartsWith('#') || !Color.TryParse(value, out _)) return false;
        shape.SetAttributeValue("fill", value);
        return Save(SelectedIndex);
    }

    internal bool Add(string kind)
    {
        if (!CanAdd || kind is not ("circle" or "ellipse" or "rect" or "line" or "polygon" or "text")) return false;
        var shape = new XElement(_root.Name.Namespace + kind, new XAttribute("fill", "#ffcb79"));
        var side = Math.Min(View.Width, View.Height) / 4;
        var width = kind == "circle" ? side : side * 1.4;
        if (kind == "line")
        {
            shape.SetAttributeValue("stroke", "#90adff");
            shape.SetAttributeValue("stroke-width", Math.Max(.25, side / 24));
            shape.SetAttributeValue("x2", 10);
            shape.SetAttributeValue("y2", 10);
            shape.Attribute("fill")!.Remove();
        }
        else if (kind == "polygon") shape.SetAttributeValue("points", "0,10 5,0 10,10");
        else if (kind == "text")
        {
            shape.Value = "Label";
            shape.SetAttributeValue("font-size", Math.Max(1, side / 3));
        }
        _root.Add(shape);
        SelectLast();
        return SetBounds(new Rect((View.Width - width) / 2, (View.Height - side) / 2, width, side));
    }

    internal bool Duplicate()
    {
        if (!CanAdd || Selected is not { } shape) return false;
        var copy = new XElement(shape);
        foreach (var item in copy.DescendantsAndSelf()) item.Attribute("id")?.Remove();
        var bounds = Bounds(copy);
        var index = SelectedIndex;
        shape.AddAfterSelf(copy);
        SelectLast();
        SelectedIndex = index + 1;
        var shift = Math.Min(View.Width, View.Height) * .035;
        return SetBounds(new Rect(bounds.X + shift, bounds.Y + shift, Math.Max(1, bounds.Width), Math.Max(1, bounds.Height)));
    }

    internal bool Remove()
    {
        if (Selected is not { } shape) return false;
        shape.Remove();
        return Save(Math.Min(SelectedIndex, Layers.Count - 2));
    }

    internal bool Order(int delta)
    {
        if (Selected is not { } shape || delta is not (-1 or 1) || Layers.ElementAtOrDefault(SelectedIndex + delta) is not { } sibling) return false;
        shape.Remove();
        if (delta > 0) sibling.AddAfterSelf(shape);
        else sibling.AddBeforeSelf(shape);
        return Save(SelectedIndex + delta);
    }

    private bool Save(int index)
    {
        if (Selected is { } selected && selected.Parent is not null && !IsShape(selected))
        {
            Restore();
            throw new InvalidOperationException("The edited layer exceeds the supported coordinate range.");
        }
        var markup = _root.ToString(SaveOptions.DisableFormatting);
        if (_before.Length + markup.Length + _after.Length > 65536)
        {
            Restore();
            throw new InvalidOperationException("The drawing would exceed the 64 KiB preview limit.");
        }
        if (markup == _history[_position].Markup) return false;
        _history.RemoveRange(_position + 1, _history.Count - _position - 1);
        _history.Add(new State(markup, index));
        if (_history.Count > HistoryLimit) _history.RemoveAt(0);
        _position = _history.Count - 1;
        SelectLast();
        Select(index);
        return true;
    }

    internal bool Step(int delta)
    {
        if (delta == -1 && CanUndo || delta == 1 && CanRedo)
        {
            _position += delta;
            Restore();
            return true;
        }
        return false;
    }

    private void Restore()
    {
        _root = Parse(_history[_position].Markup);
        SelectLast();
        Select(_history[_position].Selection);
    }
}
