using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Media;

namespace CodeAlta.Desktop.Native;

internal sealed partial class SvgDrawing
{
    private static bool ValidNumber(double value) => double.IsFinite(value) && Math.Abs(value) <= 100_000;
    internal static double SizeOfText(XElement shape) => Math.Clamp(Number(shape.Attribute("font-size")?.Value, 16), 1, 2000);

    // Numeric point lists only. Do not send authored data through a path or resource loader.
    internal static Point[]? ReadPoints(XElement shape)
    {
        if (shape.Name.LocalName == "line")
        {
            double Read(string key) => Number(shape.Attribute(key)?.Value);
            return [new(Read("x1"), Read("y1")), new(Read("x2"), Read("y2"))];
        }
        if (shape.Name.LocalName is not ("polyline" or "polygon")) return null;
        return ParsePoints(shape.Attribute("points")?.Value, shape.Name.LocalName == "polygon");
    }

    private static Point[]? ParsePoints(string? value, bool closed)
    {
        var parts = value?.Split([',', ' ', '\n', '\t', '\r'], StringSplitOptions.RemoveEmptyEntries);
        if (parts is null || parts.Length < (closed ? 6 : 4) || parts.Length > 1024 || parts.Length % 2 != 0) return null;
        var points = new Point[parts.Length / 2];
        for (var i = 0; i < points.Length; i++)
        {
            var x = Number(parts[i * 2], double.NaN);
            var y = Number(parts[i * 2 + 1], double.NaN);
            if (!ValidNumber(x) || !ValidNumber(y)) return null;
            points[i] = new Point(x, y);
        }
        return points;
    }

    internal static string[] Properties(XElement shape)
    {
        string[] coordinates = shape.Name.LocalName switch
        {
            "rect" => ["x", "y", "width", "height", "rx", "ry"],
            "circle" => ["cx", "cy", "r"],
            "ellipse" => ["cx", "cy", "rx", "ry"],
            "line" => ["x1", "y1", "x2", "y2"],
            "text" => ["text", "x", "y", "font-size"],
            _ => ["points"],
        };
        return [.. coordinates, "stroke", "stroke-width", "opacity"];
    }

    internal static string Property(XElement shape, string name) =>
        name == "text" ? shape.Value : shape.Attribute(name)?.Value ?? "";

    // Validate the entire change before touching the document. Unchanged authored attributes,
    // including paint servers and styles the native preview does not understand, stay verbatim.
    internal bool ApplyProperties(IReadOnlyDictionary<string, string> changes)
    {
        if (Selected is not { } shape) return false;
        var allowed = Properties(shape);
        var updates = new Dictionary<string, string?>();
        foreach (var (key, raw) in changes)
        {
            if (!allowed.Contains(key)) throw new InvalidOperationException("This property is not supported on the selected layer.");
            if (Property(shape, key) == raw) continue;
            var value = key == "text" ? raw : raw.Trim();
            if (value.Length == 0 && key is "stroke" or "stroke-width" or "opacity" or "rx" or "ry" && (key is not ("rx" or "ry") || shape.Name.LocalName == "rect"))
            {
                updates[key] = null;
                continue;
            }
            switch (key)
            {
                case "text":
                    if (value.Length is < 1 or > 512 || value.Any(char.IsControl))
                        throw new InvalidOperationException("Use one line of text with 1–512 characters.");
                    try { XmlConvert.VerifyXmlChars(value); }
                    catch (XmlException) { throw new InvalidOperationException("The label contains invalid characters."); }
                    break;
                case "stroke":
                    if (value != "none" && !(value.Length == 7 && value[0] == '#' && Color.TryParse(value, out _)))
                        throw new InvalidOperationException("Stroke must be #RRGGBB or none.");
                    break;
                case "points":
                    if (ParsePoints(value, shape.Name.LocalName == "polygon") is null)
                        throw new InvalidOperationException("Enter up to 512 coordinate pairs, for example 0,40 20,0 40,40.");
                    break;
                default:
                    var number = Number(value, double.NaN);
                    if (!ValidNumber(number)) throw new InvalidOperationException($"Use a number within ±100,000 for {key}.");
                    if (key == "opacity" && number is < 0 or > 1)
                        throw new InvalidOperationException("Opacity must be between 0 and 1.");
                    if (key == "font-size" && number is < 1 or > 2000)
                        throw new InvalidOperationException("Font size must be between 1 and 2,000.");
                    if (key is "width" or "height" or "r" or "rx" or "ry" or "stroke-width" && number < 0)
                        throw new InvalidOperationException($"{key} cannot be negative.");
                    value = number.ToString(CultureInfo.InvariantCulture);
                    break;
            }
            updates[key] = value;
        }
        if (updates.Count == 0) return false;
        foreach (var (name, value) in updates)
        {
            if (name == "text") shape.Value = value!;
            else shape.SetAttributeValue(name, value);
        }
        return Save(SelectedIndex);
    }
}
