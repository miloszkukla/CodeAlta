using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using CodeAlta.Artifacts;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Plugin.DesignSystem;

namespace CodeAlta.Desktop.Native;

internal sealed partial class ArtifactWindow
{
    private sealed record Part(string Key, string Label, string? Layout = null, bool Skipped = false, string? Notes = null,
        string? Mode = null, string? Tone = null, string? Transition = null)
    {
        public override string ToString() => Label;
    }

    private IReadOnlyList<ArtifactExportFormat> _formats = [];
    private List<Part> _parts = [];
    private Part? _part;
    private string? _span;
    private bool _canEdit;

    private async Task OpenAsync(string folder, string? preferred = null)
    {
        var opened = await Task.Run(() => _rpc.OpenAsync(new(_epoch, folder, _project.SpaceId), CancellationToken.None));
        var view = opened.View ?? throw new InvalidOperationException($"Could not open artifact ({opened.Status}). Choose a folder with an artifact manifest.");
        ReleaseView();
        _view = view;
        if (_history?.Matches(view) != true) _history = null;
        _delay.Stop();
        Empty.IsVisible = false;
        Workspace.IsVisible = true;
        Heading.Text = view.Title ?? Path.GetFileName(view.Folder);
        Location.Text = $"{view.TypeId}  ·  {view.Folder}";
        ToolTip.SetTip(Location, view.Folder);
        Filter();
        _part = null;
        _span = null;
        _canEdit = false;
        _parts = [];
        Actions.Children.Clear();
        Select(null);
        Bind("", readOnly: true);
        _formats = (await _rpc.FormatsAsync(new(_epoch, view.Token), CancellationToken.None)).Formats;
        Formats.ItemsSource = _formats.Select(f => f.Name).ToArray();
        Formats.SelectedIndex = _formats.Count > 0 ? 0 : -1;
        var manifest = ArtifactService.ReadManifest(view.Folder);
        _canEdit = view.FromOutside != true && manifest is { IsWritable: true, State: ArtifactManifestState.Current }
            && view.TypeId is "page" or "slides" or "design-system";
        if (view.TypeId == "slides" && _canEdit)
        {
            var deck = await OperateAsync("get-deck", new());
            foreach (var slide in deck.Output!.Value.GetProperty("slides").EnumerateArray())
            {
                var id = slide.GetProperty("id").GetString()!;
                var skipped = slide.GetProperty("skipped").GetBoolean();
                var label = $"{_parts.Count + 1}   {(skipped ? "[Hidden] " : "")}{slide.GetProperty("title").GetString() ?? id}";
                _parts.Add(new(id, label, slide.GetProperty("layout").GetString(), skipped,
                    slide.TryGetProperty("notesMarkdown", out var notes) ? notes.GetString() : null,
                    slide.GetProperty("mode").GetString(), slide.GetProperty("tone").GetString(), slide.GetProperty("transition").GetString()));
            }
        }
        else
        {
            var entry = view.TypeId switch
            {
                "design-system" => "DESIGN.md",
                "slides" => "deck.md",
                _ => manifest.Manifest?.Entry ?? "index.html",
            };
            _parts = await Task.Run(() => ArtifactArchive.ListContent(view.Folder, includeReview: false, [])
                .Where(file => IsSource(file) && !ArtifactPath.IsReserved(file))
                .Where(file => view.TypeId != "design-system" || file == entry || DesignDocumentId(file) is not null)
                .Where(file => ArtifactContent.Resolve(view.Folder, file) is not null)
                .OrderByDescending(file => file == entry).ThenBy(file => file, StringComparer.Ordinal)
                .Select(file => new Part(file, file)).ToList());
        }
        Select(null);
        if (_parts.Count == 0)
        {
            SetDirty(false);
            Message.Text = "No text sources to preview. Try opening this artifact in the browser.";
            return;
        }
        await LoadPartAsync(_parts.Find(p => p.Key == preferred) ?? _parts[0]);
    }

    internal static bool IsSource(string file) => Path.GetExtension(file).ToLowerInvariant()
        is ".md" or ".markdown" or ".html" or ".htm" or ".txt" or ".css" or ".js" or ".json" or ".svg";

    // upsert-doc trims and lowercases IDs and redirects "overview" to DESIGN.md.
    // Only offer paths that the operation writes back to exactly as selected.
    internal static string? DesignDocumentId(string file)
    {
        var id = Path.GetFileNameWithoutExtension(file);
        return ArtifactName.IsValid(id) && id != "overview" && file == $"docs/{id}.md" ? id : null;
    }

    internal static string ReadSource(string folder, string name)
    {
        var file = ArtifactContent.Resolve(folder, name) ?? throw new IOException("This file is unavailable.");
        const int limit = 1024 * 1024;
        if (new FileInfo(file.FullPath).Length > limit) throw new IOException("This source exceeds the 1 MiB editor limit.");
        var bytes = ArtifactContent.Read(folder, file) ?? throw new IOException("This file could not be read safely.");
        if (bytes.Length > limit || bytes.Contains((byte)0)) throw new IOException("Only UTF-8 text up to 1 MiB is supported.");
        return new UTF8Encoding(false, true).GetString(bytes);
    }

    private void Select(Part? part)
    {
        _binding = true;
        Sources.ItemsSource = _parts;
        Sources.SelectedItem = part;
        _binding = false;
    }

    private async Task LoadPartAsync(Part part)
    {
        if (_view is not { } view) return;
        string text;
        string? span = null;
        if (view.TypeId == "slides" && _canEdit)
        {
            var source = await OperateAsync("get-slide-source", new() { ["slideId"] = part.Key });
            var data = source.Output!.Value;
            text = data.GetProperty("markdown").GetString()!;
            span = data.GetProperty("spanSha256").GetString();
        }
        else
        {
            text = await Task.Run(() => ReadSource(view.Folder, part.Key));
            if (view.TypeId == "design-system" && part.Key == "DESIGN.md") text = DesignSystemMarkdown.StripFrontMatter(text);
        }
        var palette = _canEdit && view.TypeId == "design-system"
            ? await OperateAsync("export-format", new() { ["format"] = "tokens-json" })
            : null;
        _span = span;
        _part = part;
        Select(part);
        Actions.Children.Clear();
        if (_canEdit && view.TypeId == "slides") SlideTools(part);
        if (palette?.Output is { } output) ColorTools(view.Folder, output.GetProperty("content").GetString()!);
        Bind(text, !_canEdit);
    }

    private void Bind(string text, bool readOnly)
    {
        _binding = true;
        try
        {
            Editor.IsReadOnly = readOnly;
            Editor.IsUndoEnabled = false;
            Editor.Text = text;
            Editor.CaretIndex = 0;
            _saved = Editor.Text ?? "";
        }
        finally
        {
            Editor.IsUndoEnabled = true;
            _binding = false;
        }
        SourceLabel.Text = readOnly ? "SOURCE  ·  READ ONLY" : _span is null ? "SOURCE" : "SLIDE MARKDOWN";
        SetDirty(false);
        Render();
    }

    private void Render()
    {
        _delay.Stop();
        if (!PreviewArea.IsVisible || _part is null)
        {
            Preview.Content = null;
            return;
        }
        try
        {
            var text = Editor.Text ?? "";
            Preview.Content = ArtifactPreview.Render(_part.Key, text, _span is not null,
                Editor.IsReadOnly ? null : updated =>
                {
                    if (Editor.Text != text) return;
                    // Preserve canvas selection and its local history through visual edits.
                    _binding = true;
                    try { Editor.Text = updated; }
                    finally { _binding = false; }
                    text = Editor.Text ?? "";
                    SetDirty(text != _saved);
                }, light: _part.Mode == "light");
        }
        catch (Exception ex) { Preview.Content = new TextBlock { Text = ex.Message, TextWrapping = TextWrapping.Wrap }; }
    }

    private async Task<ArtifactOperationOutcome> OperateAsync(string operation, JsonObject input)
    {
        var view = _view ?? throw new InvalidOperationException("No artifact selected.");
        if (!_canEdit) throw new InvalidOperationException("This artifact is read-only.");
        var result = await Task.Run(() => ApplyAsync(_host.Artifacts.InSpace(_project.SpaceId), _host.ArtifactPlaces, view, operation, input));
        if (view.TypeId == "slides" && _part is { } part && operation is not ("get-deck" or "get-slide-source") && result.Revision != view.Revision)
            _history = SlideRevision.Capture(view, part.Key, result);
        return result;
    }

    internal static async Task<ArtifactOperationOutcome> ApplyAsync(ArtifactService artifacts, ArtifactPlaces places,
        ArtifactViewOpened view, string operation, JsonObject input)
    {
        var place = await CheckPlaceAsync(places, view);
        using var json = JsonDocument.Parse(input.ToJsonString());
        return await artifacts.RunOperationAsync(view.Folder, operation, json.RootElement, view.Revision,
            place.Repository?.ProjectPath, place.OfProject, allowCode: false, includeDiagnostics: false, CancellationToken.None);
    }

    private static async Task<ArtifactPlace> CheckPlaceAsync(ArtifactPlaces places, ArtifactViewOpened view)
    {
        var place = await places.LocateAsync(view.Folder, CancellationToken.None);
        if (view.FromOutside == true || place.FromOutside || place.Repository?.Id != view.ProjectId)
            throw new InvalidOperationException("The artifact is outside its original project. Reopen it first.");
        return place;
    }

    private async Task SaveAsync()
    {
        if (!_dirty || !_canEdit || _part is null || _view is null) return;
        var text = Editor.Text ?? "";
        if (Encoding.UTF8.GetByteCount(text) > 1024 * 1024 || text.Contains('\0'))
            throw new InvalidOperationException("Only UTF-8 text up to 1 MiB can be saved here.");
        var key = _part.Key;
        switch (_view.TypeId)
        {
            case "slides":
                await OperateAsync("set-slide-source", new() { ["slideId"] = key, ["markdown"] = text, ["expectedSpanSha256"] = _span });
                break;
            case "design-system" when key == "DESIGN.md":
                await OperateAsync("update-guidelines", new() { ["markdown"] = text });
                break;
            case "design-system":
                var id = DesignDocumentId(key) ?? throw new InvalidOperationException("This guide cannot be saved under its original filename.");
                await OperateAsync("upsert-doc", new() { ["id"] = id, ["markdown"] = text });
                break;
            case "page":
                await OperateAsync("write-file", new() { ["path"] = key, ["content"] = text });
                break;
            default:
                return;
        }
        _saved = text;
        SetDirty(false);
        await OpenAsync(_view.Folder, key);
        Message.Text = "Saved";
    }

    private void AddAction(string label, Func<Task> command)
    {
        var button = new Button { Content = label, Margin = new Thickness(0, 0, 6, 4) };
        button.Click += (_, _) => _ = RunAsync(command);
        Actions.Children.Add(button);
    }

    private void ColorTools(string folder, string resolvedTokens)
    {
        var swatches = new ComboBox { Width = 205, Margin = new Thickness(0, 0, 6, 4), PlaceholderText = "Choose a color" };
        var value = new TextBox { Width = 100, PlaceholderText = "#90adff", Margin = new Thickness(0, 0, 6, 4) };
        var sample = new Border { Width = 30, Height = 30, CornerRadius = new CornerRadius(6), Margin = new Thickness(0, 0, 6, 4) };
        var colors = new List<(string Mode, string Path, string Color)>();
        using var tokens = JsonDocument.Parse(resolvedTokens);
        foreach (var mode in tokens.RootElement.EnumerateObject())
        foreach (var token in mode.Value.EnumerateObject())
            if (token.Value.GetString() is { } hex && hex.StartsWith('#') && Color.TryParse(hex, out _))
                colors.Add((mode.Name, token.Name, hex));
        var path = new TextBox { Width = 160, PlaceholderText = "color.accent", Margin = new Thickness(0, 0, 6, 4) };
        swatches.ItemsSource = colors.Select(c => $"{c.Mode} · {c.Path}").Append("+ New color").ToArray();
        swatches.SelectionChanged += (_, _) =>
        {
            if (swatches.SelectedIndex < 0) return;
            path.IsVisible = swatches.SelectedIndex == colors.Count;
            value.Text = path.IsVisible ? "#90adff" : colors[swatches.SelectedIndex].Color;
        };
        value.TextChanging += (_, _) => sample.Background = Color.TryParse(value.Text ?? "", out var color) ? new SolidColorBrush(color) : null;
        swatches.SelectedIndex = 0;
        Actions.Children.Add(swatches);
        Actions.Children.Add(path);
        Actions.Children.Add(value);
        Actions.Children.Add(sample);
        AddAction("Set color", async () =>
        {
            var hex = value.Text?.Trim() ?? "";
            if (hex.Length != 7 || !hex.StartsWith('#') || !Color.TryParse(hex, out _)) throw new InvalidOperationException("Enter a color in #RRGGBB format.");
            var input = new JsonObject { ["type"] = "color", ["value"] = hex };
            if (swatches.SelectedIndex == colors.Count)
            {
                var name = path.Text?.Trim();
                if (string.IsNullOrEmpty(name) || !name.StartsWith("color.", StringComparison.Ordinal) || colors.Any(c => c.Path == name))
                    throw new InvalidOperationException("Enter a new color name such as color.accent.");
                input["path"] = name;
            }
            else
            {
                var token = colors[swatches.SelectedIndex];
                input["path"] = token.Path;
                input["mode"] = token.Mode;
            }
            await OperateAsync("set-token", input);
            await OpenAsync(folder, _part?.Key);
        });
    }
}
