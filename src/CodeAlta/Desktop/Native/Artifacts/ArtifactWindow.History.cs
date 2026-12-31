using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using CodeAlta.Artifacts;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Native;

/// <summary>An inverse supplied by the built-in slide operation, bound to its exact resulting revision.</summary>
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

/// <summary>Per-window history. The service checks the revision again when applying an inverse on disk.</summary>
internal sealed class SlideHistory
{
    private const int MaximumEdits = 50;
    private const int MaximumChars = 8 * 1024 * 1024;
    private readonly List<SlideRevision> _undo = [];
    private readonly List<SlideRevision> _redo = [];

    internal SlideRevision? Undo => _undo.LastOrDefault();
    internal SlideRevision? Redo => _redo.LastOrDefault();

    internal void OnOpen(ArtifactViewOpened view)
    {
        if (Undo?.Matches(view) == false) _undo.Clear();
        if (Redo?.Matches(view) == false) _redo.Clear();
    }

    internal void Record(ArtifactViewOpened view, string slide, ArtifactOperationOutcome result, SlideRevision? replay = null)
    {
        OnOpen(view);
        if (result.Revision == view.Revision) return;
        if (replay is null) _redo.Clear();
        else
        {
            var source = replay.Redo ? _redo : _undo;
            if (source.LastOrDefault() != replay) throw new InvalidOperationException("The deck history changed. Reload the deck.");
            source.RemoveAt(source.Count - 1);
        }

        var target = replay is { Redo: false } ? _redo : _undo;
        if (SlideRevision.Capture(view, slide, result, redo: target == _redo) is not { } entry)
        {
            target.Clear();
            return;
        }
        target.Add(entry);
        // A large source restoration must not retain an entire deck for each edit.
        var size = _undo.Sum(e => e.Input.Length) + _redo.Sum(e => e.Input.Length);
        while (_undo.Count + _redo.Count > MaximumEdits || size > MaximumChars)
        {
            var oldest = _undo.Count > _redo.Count ? _undo : _redo;
            size -= oldest[0].Input.Length;
            oldest.RemoveAt(0);
        }
    }
}

internal sealed partial class ArtifactWindow
{
    private readonly SlideHistory _history = new();

    private async Task ReplayAsync(SlideRevision entry)
    {
        if (_dirty || _part is null || _view is not { } view || !entry.Matches(view) ||
            entry != (entry.Redo ? _history.Redo : _history.Undo)) return;
        await OperateAsync(entry.Operation, JsonNode.Parse(entry.Input)!.AsObject(), entry);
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
