using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CodeAlta.Desktop.Mcp;
using CodeAlta.Desktop.Ui;

namespace CodeAlta.Desktop.Native;

/// <summary>Native controls have no DOM. Address only the controls of a fresh snapshot in the active workspace.</summary>
internal sealed class NativeUiTools
{
    private readonly Dictionary<string, WeakReference<Control>> _controls = [];
    private NativeWindow? _main;
    private int _revision;

    internal void Attach(NativeWindow window) => _main = window;

    internal void Refresh() => Dispatcher.UIThread.Post(() =>
    {
        if (_main is { IsClosing: false } window) window.MainPane.RefreshWorkspace();
    });

    internal IReadOnlyList<DesktopMcpTool> Tools =>
    [
        Tool("take_snapshot", "List visible controls and text in the active Avalonia workspace. Uids expire on the next snapshot.",
            """{"type":"object","properties":{}}""", true),
        Tool("take_screenshot", "Capture the active Avalonia workspace as a PNG.",
            """{"type":"object","properties":{}}""", true),
        Tool("click", "Activate a button or select a visible row by its uid.",
            """{"type":"object","properties":{"uid":{"type":"string"}},"required":["uid"]}""", false),
        Tool("fill", "Replace the contents of an editable text control by uid.",
            """{"type":"object","properties":{"uid":{"type":"string"},"value":{"type":"string"}},"required":["uid","value"]}""", false),
        Tool("press_key", "Use a workspace shortcut or send the focused prompt with Enter.",
            """{"type":"object","properties":{"key":{"type":"string","enum":["Enter","Escape","Control+P","Control+N","Control+F","Control+Tab"]}},"required":["key"]}""", false),
    ];

    private DesktopMcpTool Tool(string name, string description, string schema, bool readOnly)
    {
        using var document = JsonDocument.Parse(schema);
        return new(name, description, document.RootElement.Clone(), readOnly, async (args, token) =>
            await Dispatcher.UIThread.InvokeAsync(() => Invoke(name, args), DispatcherPriority.Normal, token));
    }

    private DesktopUiToolResult Invoke(string name, JsonElement args)
    {
        if (_main is not { IsClosing: false } main) return DesktopUiToolResult.Error("The workspace is unavailable.");
        var window = main.ActiveWorkspace;
        if (main.HasOpenDialog || !window.IsVisible || !window.IsEffectivelyEnabled || window.IsClosing || !window.MainPane.Ready)
            return DesktopUiToolResult.Error("Finish any open dialog in CodeAlta first.");
        if (name == "take_snapshot")
        {
            _controls.Clear();
            _revision++;
            var text = new StringBuilder("CodeAlta · Avalonia\n");
            foreach (var control in window.GetVisualDescendants().OfType<Control>())
            {
                if (!control.IsEffectivelyVisible || control.Bounds.Width <= 0 || control.Bounds.Height <= 0) continue;
                if (control is TextBlock block)
                {
                    if (!string.IsNullOrEmpty(block.Text)) text.AppendLine(block.Text);
                }
                else if (control is Button or TextBox or ListBoxItem && CanAct(control))
                {
                    var id = $"{_revision}_{_controls.Count}";
                    _controls[id] = new(control);
                    var label = AutomationProperties.GetName(control) ?? control.Name ?? (control as ContentControl)?.Content as string;
                    text.Append("uid=").Append(id).Append(' ').Append(control.GetType().Name).Append(' ').AppendLine(label);
                }
                if (text.Length > 120_000 || _controls.Count >= 2000) { text.AppendLine("…"); break; }
            }
            return new(text.ToString(), [], false);
        }
        if (name == "take_screenshot")
        {
            var size = PixelSize.FromSize(window.ClientSize, 1);
            if (size.Width <= 0 || size.Height <= 0 || (long)size.Width * size.Height > 16_000_000)
                return DesktopUiToolResult.Error("Resize the window before taking a screenshot.");
            using var bitmap = new RenderTargetBitmap(size);
            bitmap.Render(window);
            using var buffer = new MemoryStream();
            bitmap.Save(buffer, PngBitmapEncoderOptions.Default);
            return new("Workspace", [new(buffer.ToArray(), "image/png")], false);
        }

        string? Argument(string key) => args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var item)
            && item.ValueKind == JsonValueKind.String ? item.GetString() : null;
        if (name == "press_key")
            return window.Active.InvokeShortcut(Argument("key")) ? new("OK", [], false) : DesktopUiToolResult.Error("Shortcut unavailable.");

        if (!_controls.TryGetValue(Argument("uid") ?? "", out var reference) || !reference.TryGetTarget(out var target)
            || TopLevel.GetTopLevel(target) != window || !target.IsEffectivelyVisible || !CanAct(target))
            return DesktopUiToolResult.Error("Control unavailable. Take a new snapshot.");
        switch (name, target)
        {
            case ("click", Button button):
                if (button.Flyout is not null) button.Flyout.ShowAt(button);
                else button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                break;
            case ("click", ListBoxItem row):
                row.IsSelected = true;
                break;
            case ("fill", TextBox { IsReadOnly: false } box) when Argument("value") is { } value:
                box.Focus();
                box.Text = value;
                box.CaretIndex = value.Length;
                break;
            default:
                return DesktopUiToolResult.Error("That control does not support this action.");
        }
        return new("OK", [], false);
    }

    // Only the person at the keyboard answers a permission request or edits a password.
    private static bool CanAct(Control control) => control.IsEffectivelyEnabled
        && control is not TextBox { PasswordChar: not '\0' }
        && !control.GetVisualAncestors().OfType<Control>().Any(c => c.Name == "Review");
}
