using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Media;

namespace CodeAlta.Desktop.Native;

/// <summary>All geometry is measured in the viewBox's units. Dragging only changes the draft at pointer release.</summary>
internal sealed partial class SvgEditor
{
    private readonly SvgDrawing _drawing;
    private readonly Action<string>? _change;
    private readonly Canvas _surface;
    private readonly ComboBox _picker = new() { Width = 136 };
    private readonly TextBox _fill = new() { Width = 94, PlaceholderText = "#RRGGBB" };
    private readonly TextBlock _hint = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, Classes = { "muted" } };
    private readonly WrapPanel _commands = new();
    private readonly Border _outline;
    private readonly Border _grip;
    private readonly List<Control> _visuals = [];
    private readonly List<(Button Button, Func<bool> Enabled)> _buttons = [];
    private bool _updating;
    private bool _acting;

    internal SvgEditor(SvgDrawing drawing, Action<string>? change)
    {
        _drawing = drawing;
        _change = change;
        var unit = Math.Min(drawing.View.Width, drawing.View.Height) / 400;
        _surface = new Canvas
        {
            Width = drawing.View.Width, Height = drawing.View.Height, ClipToBounds = true,
            Background = Brushes.White, Focusable = change is not null,
        };
        _outline = new Border { BorderBrush = Brushes.DeepSkyBlue, BorderThickness = new Thickness(unit * 2), IsHitTestVisible = false };
        _grip = new Border
        {
            Width = unit * 17, Height = unit * 17, CornerRadius = new CornerRadius(unit * 4),
            Background = Brushes.DodgerBlue, BorderBrush = Brushes.White, BorderThickness = new Thickness(unit * 2),
        };
        Content = new StackPanel
        {
            Spacing = 10,
            Children = { new Viewbox { Stretch = Stretch.Uniform, MaxHeight = 510, Child = _surface } },
        };
        if (change is not null)
        {
            _picker.SelectionChanged += (_, _) => { if (!_updating) Choose(_picker.SelectedIndex); };
            _surface.KeyDown += OnKeyDown;
            EnableDrag(_grip, -1, resize: true);
            _picker.Margin = _fill.Margin = new Thickness(0, 0, 4, 5);
            _commands.Children.Add(_picker);
            _commands.Children.Add(_fill);
            Command("Set fill", () =>
            {
                if (_fill.Text is not { Length: 7 } hex || !hex.StartsWith('#') || !Color.TryParse(hex, out _))
                {
                    _hint.Text = "Enter a color in #RRGGBB format.";
                    _fill.Focus();
                    _fill.SelectAll();
                    return false;
                }
                return drawing.SetFill(hex);
            }, () => drawing.Selected is { } current && current.Name.LocalName != "line");
            Command("Undo", () => drawing.Step(-1), () => drawing.CanUndo);
            Command("Redo", () => drawing.Step(1), () => drawing.CanRedo);
            Command("Lower", () => drawing.Order(-1), () => drawing.SelectedIndex > 0);
            Command("Raise", () => drawing.Order(1), () => drawing.SelectedIndex >= 0 && drawing.SelectedIndex + 1 < drawing.Layers.Count);
            Command("Duplicate", drawing.Duplicate, () => drawing.Selected is not null && drawing.CanAdd);
            Command("Delete", drawing.Remove);
            Command("+ Rectangle", () => drawing.Add("rect"), () => drawing.CanAdd);
            Command("+ Circle", () => drawing.Add("circle"), () => drawing.CanAdd);
            Command("+ Ellipse", () => drawing.Add("ellipse"), () => drawing.CanAdd);
            Command("+ Triangle", () => drawing.Add("polygon"), () => drawing.CanAdd);
            Command("+ Line", () => drawing.Add("line"), () => drawing.CanAdd);
            Command("+ Text", () => drawing.Add("text"), () => drawing.CanAdd);
            Content.Children.Add(_hint);
            Content.Children.Add(_commands);
            Content.Children.Add(_inspector);
        }
        Redraw();
    }

    internal StackPanel Content { get; }

    private void Command(string title, Func<bool> edit, Func<bool>? enabled = null)
    {
        var button = new Button { Content = title, Margin = new Thickness(0, 0, 4, 5) };
        button.Click += (_, _) => Edit(edit);
        _buttons.Add((button, enabled ?? (() => _drawing.Selected is not null)));
        _commands.Children.Add(button);
    }

    private void Redraw()
    {
        _surface.Children.Clear();
        _visuals.Clear();
        var labels = new List<string>();
        foreach (var element in _drawing.Layers)
        {
            var shape = Layer(element);
            var bounds = _drawing.Bounds(element);
            Position(shape, bounds);
            if (_change is not null) EnableDrag(shape, _visuals.Count, resize: false);
            _surface.Children.Add(shape);
            _visuals.Add(shape);
            labels.Add($"{_visuals.Count}  {element.Attribute("id")?.Value ?? element.Name.LocalName}");
        }
        if (_change is null) return;
        _surface.Children.Add(_outline);
        _surface.Children.Add(_grip);
        _updating = true;
        _picker.ItemsSource = labels;
        _updating = false;
        Choose(_drawing.SelectedIndex);
    }

    private void Choose(int index)
    {
        _drawing.Select(index);
        _updating = true;
        _picker.SelectedIndex = _drawing.SelectedIndex;
        _updating = false;
        _outline.IsVisible = _drawing.Selected is not null;
        _grip.IsVisible = _drawing.Selected is { } current && current.Name.LocalName != "text";
        _fill.Text = _drawing.Selected?.Attribute("fill")?.Value;
        _fill.IsEnabled = _drawing.Selected is { } selected && selected.Name.LocalName != "line";
        Inspect();
        foreach (var (button, enabled) in _buttons) button.IsEnabled = enabled();
        if (_drawing.Selected is { } shape) ShowBounds(_drawing.Bounds(shape));
        else _hint.Text = "No editable layers. Add a shape or edit the SVG source.";
    }

    private void ShowBounds(Rect rect)
    {
        Position(_visuals[_drawing.SelectedIndex], rect);
        Position(_outline, rect);
        Canvas.SetLeft(_grip, Math.Clamp(rect.Right - _grip.Width / 2, 0, _surface.Width - _grip.Width));
        Canvas.SetTop(_grip, Math.Clamp(rect.Bottom - _grip.Height / 2, 0, _surface.Height - _grip.Height));
        var size = _grip.IsVisible ? $"{rect.Width:0.#} × {rect.Height:0.#}   ·   Drag a corner to resize." : "Use Position and style to edit text.";
        _hint.Text = $"{size} Drag to move or nudge with arrow keys.";
    }

    private static void Position(Control element, Rect rect)
    {
        Canvas.SetLeft(element, rect.X);
        Canvas.SetTop(element, rect.Y);
        element.Width = rect.Width;
        element.Height = rect.Height;
    }

    private void Edit(Func<bool> action)
    {
        try
        {
            if (!action()) return;
            Redraw();
            _change?.Invoke(_drawing.Source);
        }
        catch (InvalidOperationException ex)
        {
            Redraw();
            _hint.Text = ex.Message;
        }
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (_acting) return;
        e.Handled = true;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta))
        {
            if (e.Key == Key.Z) Edit(() => _drawing.Step(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 1 : -1));
            else if (e.Key == Key.Y) Edit(() => _drawing.Step(1));
            else if (e.Key == Key.D) Edit(_drawing.Duplicate);
            else e.Handled = false;
        }
        else if (e.Key == Key.Delete) Edit(_drawing.Remove);
        else if (e.Key is Key.Left or Key.Up or Key.Down or Key.Right && _drawing.Selected is { } element)
        {
            var step = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 10 : 1;
            var bounds = _drawing.Bounds(element);
            var dx = e.Key == Key.Left ? -step : e.Key == Key.Right ? step : 0;
            var dy = e.Key == Key.Up ? -step : e.Key == Key.Down ? step : 0;
            Edit(() => _drawing.SetBounds(new Rect(bounds.X + dx, bounds.Y + dy, bounds.Width, bounds.Height)));
        }
        else e.Handled = false;
    }

    private void EnableDrag(Control element, int index, bool resize)
    {
        Point? origin = null;
        Rect original = default;
        Rect draft = default;
        element.PointerPressed += (_, e) =>
        {
            if (_acting || !e.GetCurrentPoint(_surface).Properties.IsLeftButtonPressed) return;
            if (!resize) Choose(index);
            if (_drawing.Selected is not { } target) return;
            _surface.Focus();
            _acting = true;
            origin = e.GetPosition(_surface);
            original = draft = _drawing.Bounds(target);
            e.Pointer.Capture(element);
            e.Handled = true;
        };
        element.PointerMoved += (_, e) =>
        {
            if (origin is not { } point) return;
            var delta = e.GetPosition(_surface) - point;
            if (resize)
            {
                var min = Math.Min(_drawing.View.Height, _drawing.View.Width) / 100;
                var w = Math.Max(min, original.Width + delta.X);
                var h = Math.Max(min, original.Height + delta.Y);
                if (_drawing.Selected?.Name.LocalName == "circle") w = h = Math.Abs(delta.X) > Math.Abs(delta.Y) ? w : h;
                draft = new Rect(original.X, original.Y, w, h);
            }
            else draft = new Rect(original.X + delta.X, original.Y + delta.Y, original.Width, original.Height);
            ShowBounds(draft);
        };
        element.PointerReleased += (_, e) =>
        {
            if (origin is null) return;
            origin = null;
            _acting = false;
            e.Pointer.Capture(null);
            if (draft != original) Edit(() => _drawing.SetBounds(draft));
            e.Handled = true;
        };
        element.PointerCaptureLost += (_, _) =>
        {
            if (origin is null) return;
            origin = null;
            _acting = false;
            ShowBounds(original);
        };
    }
}
