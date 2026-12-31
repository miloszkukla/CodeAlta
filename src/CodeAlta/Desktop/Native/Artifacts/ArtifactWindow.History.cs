using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using CodeAlta.Artifacts;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Native;

/// <summary>The inverse comes from the built-in slide operation. Keep only the latest local change, bound to its exact resulting revision.</summary>
internal sealed record SlideRevision(string Folder, string? Project, string? Id, string Revision, string Slide, string Operation, string Input, bool Redo)
{
    internal static SlideRevision? Capture(ArtifactViewOpened view, string slide, ArtifactOperationOutcome result, bool redo = false)
    {
        if (view.TypeId != "slides" || view.FromOutside == true || result.Revision == view.Revision ||
            result.Undo is not { Input: { ValueKind: JsonValueKind.Object } input } inverse ||
            inverse.Operation is not ("restore-sources" or "patch-span" or "set-notes" or "set-slide" or "change-layout" or "delete-slides"))
            return null;
        var json = input.GetRawText();
        return json.Length > 4 * 1024 * 1024 ? null : new(view.Folder, view.ProjectId, view.Id, result.Revision, slide, inverse.Operation, json, redo);
    }

    internal bool Matches(ArtifactViewOpened view) => view.TypeId == "slides" && view.FromOutside != true &&
        view.Folder == Folder && view.ProjectId == Project && view.Id == Id && view.Revision == Revision;
}

internal sealed partial class ArtifactWindow
{
    private SlideRevision? _history;

    private async Task ReplayAsync(SlideRevision entry)
    {
        if (_dirty || _part is not { } current || _view is not { } view || entry != _history || !entry.Matches(view)) return;
        var result = await OperateAsync(entry.Operation, JsonNode.Parse(entry.Input)!.AsObject());
        _history = SlideRevision.Capture(view, current.Key, result, !entry.Redo);
        await OpenAsync(view.Folder, entry.Slide);
    }

    private async Task<JsonObject?> AppearanceAsync(Part part)
    {
        var form = new StackPanel { Spacing = 10 };
        var options = new Dictionary<string, ComboBox>();
        void Add(string id, string label, string? current, params string[] choices)
        {
            var field = new ComboBox
            {
                ItemsSource = new[] { "Use deck default" }.Concat(choices).ToArray(),
                SelectedIndex = Array.IndexOf(choices, current) + 1,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            field.SelectionChanged += (_, _) => options[id] = field;
            form.Children.Add(new TextBlock { Text = label });
            form.Children.Add(field);
        }
        Add("mode", "Color mode", part.Mode, "light", "dark");
        Add("tone", "Background", part.Tone, "surface", "surface-alt", "accent", "inverted");
        Add("transition", "Transition", part.Transition, "none", "fade", "push", "magic");
        form.Children.Add(new TextBlock
        {
            Text = "Changes apply to this slide. Open the saved deck in a browser to see the theme and transitions.",
            TextWrapping = TextWrapping.Wrap, Classes = { "muted" },
        });
        if (!await LibraryWindow.AskAsync(this, "Slide appearance", form, "Apply")) return null;
        var patch = new JsonObject { ["id"] = part.Key };
        foreach (var (key, field) in options)
            if (field.SelectedIndex >= 0) patch[key] = field.SelectedIndex == 0 ? null : field.SelectedItem as string;
        return patch.Count > 1 ? patch : null;
    }
}
