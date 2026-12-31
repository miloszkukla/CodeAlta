using System.Globalization;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;

namespace CodeAlta.Desktop.Native;

internal sealed partial class SvgEditor
{
    private readonly Expander _inspector = new()
    {
        Header = "Position and style", HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
    };

    private static Control Layer(XElement element)
    {
        double Numeric(string name, double fallback = 0) =>
            double.TryParse(element.Attribute(name)?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            && double.IsFinite(value) ? Math.Clamp(value, 0, 100000) : fallback;
        static IBrush Paint(string? value) => Color.TryParse(value ?? "", out var color) ? new SolidColorBrush(color) : Brushes.Transparent;
        var fill = Paint(element.Attribute("fill")?.Value ?? "black");
        var opacity = Math.Clamp(Numeric("opacity", 1), 0, 1);
        if (element.Name.LocalName == "text")
        {
            return new TextBlock
            {
                Text = element.Value, FontSize = SvgDrawing.SizeOfText(element), Foreground = fill, Opacity = opacity,
                FontWeight = element.Attribute("font-weight")?.Value is "bold" or "700" ? FontWeight.Bold : FontWeight.Normal,
                TextWrapping = TextWrapping.NoWrap, ClipToBounds = false,
            };
        }

        Shape shape;
        if (SvgDrawing.ReadPoints(element) is { } points)
        {
            var left = points.Min(point => point.X);
            var top = points.Min(point => point.Y);
            Point Local(Point p) => new(p.X - left, p.Y - top);
            var path = new StreamGeometry();
            using (var context = path.Open())
            {
                context.BeginFigure(Local(points[0]), element.Name.LocalName != "line");
                foreach (var point in points.Skip(1)) context.LineTo(Local(point));
                context.EndFigure(element.Name.LocalName == "polygon");
            }
            shape = new Avalonia.Controls.Shapes.Path { Data = path, Stretch = Stretch.Fill };
        }
        else if (element.Name.LocalName == "rect")
        {
            shape = new Rectangle { RadiusX = Numeric("rx", Numeric("ry")), RadiusY = Numeric("ry", Numeric("rx")) };
        }
        else shape = new Ellipse();
        shape.Fill = element.Name.LocalName == "line" ? null : fill;
        shape.Stroke = element.Attribute("stroke") is { Value: not "none" } stroke ? Paint(stroke.Value) : null;
        shape.StrokeThickness = shape.Stroke is null ? 0 : Numeric("stroke-width", 1);
        shape.Opacity = opacity;
        return shape;
    }

    private void Inspect()
    {
        if (_drawing.Selected is not { } shape)
        {
            _inspector.Content = null;
            _inspector.IsVisible = false;
            return;
        }
        _inspector.IsVisible = true;
        var fields = new Dictionary<string, TextBox>();
        var controls = new WrapPanel();
        foreach (var name in SvgDrawing.Properties(shape))
        {
            var label = name switch
            {
                "text" => "Label",
                "x" or "y" or "x1" or "x2" or "y1" or "y2" => name.ToUpperInvariant(),
                "cx" => "Center X", "cy" => "Center Y", "rx" => "Radius X", "ry" => "Radius Y", "r" => "Radius",
                "opacity" => "Opacity (0–1)", "stroke-width" => "Stroke width", "stroke" => "Stroke",
                "font-size" => "Font size", "points" => "Points (x,y pairs)",
                "width" => "Width", "height" => "Height", _ => name,
            };
            var box = fields[name] = new TextBox
            {
                Width = name is "text" or "points" ? 205 : 100,
                Text = SvgDrawing.Property(shape, name),
                PlaceholderText = name switch { "stroke" => "#RRGGBB", "opacity" or "stroke-width" => "1", _ => "" },
            };
            AutomationProperties.SetName(box, label);
            controls.Children.Add(new StackPanel
            {
                Margin = new Thickness(0, 0, 7, 7), Spacing = 3,
                Children = { new TextBlock { Text = label, FontSize = 12, Classes = { "muted" } }, box },
            });
        }
        var apply = new Button { Content = "Apply properties", Classes = { "accent" } };
        var message = new TextBlock
        {
            Text = "Use SVG coordinates. Stylesheets, transforms and nested artwork may only appear in the browser.",
            TextWrapping = TextWrapping.Wrap, FontSize = 12, Classes = { "muted" },
        };
        apply.Click += (_, _) =>
        {
            if (_drawing.Selected != shape) return;
            try
            {
                var values = fields.ToDictionary(pair => pair.Key, pair => pair.Value.Text ?? "");
                if (!_drawing.ApplyProperties(values)) return;
                Redraw();
                _change?.Invoke(_drawing.Source);
            }
            catch (InvalidOperationException ex)
            {
                message.Text = ex.Message;
                message.Foreground = Brush.Parse("#ffbd99");
                if (_drawing.Selected != shape)
                {
                    Redraw();
                    _hint.Text = ex.Message;
                }
            }
        };
        _inspector.Content = new StackPanel { Spacing = 8, Children = { controls, apply, message } };
    }
}
