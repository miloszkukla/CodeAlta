using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using CodeAlta.Artifacts;
using CodeAlta.Plugin.Slides.Compile;

namespace CodeAlta.Desktop.Native;

internal sealed partial class ArtifactWindow
{
    private void SlideTools(Part part)
    {
        var index = _parts.IndexOf(part);
        async Task EditAsync(string operation, JsonObject input)
        {
            if (_dirty || _part != part || _view is not { } view) return;
            var result = await OperateAsync(operation, input);
            var active = operation switch
            {
                "insert-slide" => result.Output?.GetProperty("slideId").GetString(),
                "duplicate-slides" => result.Output?.GetProperty("createdIds")[0].GetString(),
                "delete-slides" => _parts[index + 1 < _parts.Count ? index + 1 : index - 1].Key,
                _ => part.Key,
            };
            await OpenAsync(view.Folder, active);
        }

        Task MoveAsync(int position) => EditAsync("move-slides", new()
        {
            ["ids"] = new JsonArray(part.Key),
            ["before"] = InsertBefore(_parts.Select(p => p.Key).ToArray(), index, position),
        });

        AddAction("Present", () => PresentAsync(part));
        AddAction("Presenter view", () => PresentAsync(part, presenter: true));
        AddAction("+ Slide", () => EditAsync("insert-slide", new() { ["after"] = part.Key, ["title"] = "New slide" }));
        AddAction("Duplicate", () => EditAsync("duplicate-slides", new() { ["ids"] = new JsonArray(part.Key) }));
        if (index > 0) AddAction("Earlier", () => MoveAsync(index - 1));
        if (index + 1 < _parts.Count) AddAction("Later", () => MoveAsync(index + 1));
        if (_parts.Count > 2) AddAction("Move to…", async () =>
        {
            var destination = new ComboBox
            {
                ItemsSource = _parts.Select((item, i) => i == index ? $"Keep position {i + 1}" :
                    $"Position {i + 1} · {(i < index ? "before" : "after")} {item.Label}").ToArray(),
                SelectedIndex = index, HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            if (await LibraryWindow.AskAsync(this, "Move slide", destination, "Move") && destination.SelectedIndex >= 0 && destination.SelectedIndex != index)
                await MoveAsync(destination.SelectedIndex);
        });
        AddAction("Speaker notes", () => NotesAsync(part));
        AddAction("Appearance…", async () =>
        {
            if (await AppearanceAsync(part) is { } input) await EditAsync("set-slide", input);
        });
        if (_parts.Any(other => other != part && !other.Skipped))
        {
            AddAction("Delete slide…", async () =>
            {
                var confirm = new TextBlock
                {
                    Text = $"Delete {part.Label} and its speaker notes? If this slide uses a separate Markdown file, the file will be deleted too.",
                    TextWrapping = TextWrapping.Wrap,
                };
                if (await LibraryWindow.AskAsync(this, "Delete slide?", confirm, "Delete"))
                    await EditAsync("delete-slides", new() { ["ids"] = new JsonArray(part.Key) });
            });
        }
        if (_history.Undo is { } undo) AddAction("Undo deck edit", () => ReplayAsync(undo));
        if (_history.Redo is { } redo) AddAction("Redo deck edit", () => ReplayAsync(redo));
        if (part.Skipped || _parts.Any(p => p != part && !p.Skipped))
            AddAction(part.Skipped ? "Show slide" : "Hide slide", () => EditAsync("set-slide", new() { ["id"] = part.Key, ["skip"] = !part.Skipped }));

        var layout = new ComboBox
        {
            ItemsSource = SlideLayoutRecipes.AllIds, SelectedItem = part.Layout,
            PlaceholderText = "Layout", Margin = new Thickness(0, 0, 6, 4),
        };
        Actions.Children.Add(layout);
        AddAction("Apply layout", () => layout.SelectedItem is string choice && choice != part.Layout
            ? EditAsync("change-layout", new() { ["slideId"] = part.Key, ["layout"] = choice }) : Task.CompletedTask);
    }

    /// <summary>The service inserts before an existing slide, or at the end for null.</summary>
    internal static string? InsertBefore(IReadOnlyList<string> ids, int from, int to)
    {
        if ((uint)from >= (uint)ids.Count || (uint)to >= (uint)ids.Count) throw new ArgumentOutOfRangeException(nameof(to));
        if (from == to) throw new ArgumentException("Choose a different position.", nameof(to));
        return ids.ElementAtOrDefault(to > from ? to + 1 : to);
    }

    private async Task NotesAsync(Part part)
    {
        if (_dirty || _view is not { } view || part != _part) return;
        var editor = new TextBox
        {
            Text = part.Notes, PlaceholderText = "Private notes for this slide", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            VerticalContentAlignment = VerticalAlignment.Top, MinHeight = 120, Padding = new Thickness(12),
        };
        ScrollViewer.SetVerticalScrollBarVisibility(editor, ScrollBarVisibility.Auto);
        var notice = new TextBlock { Text = "Speaker notes are excluded from the audience presentation.", TextWrapping = TextWrapping.Wrap };
        var dialog = new Window
        {
            Title = $"Speaker notes · {part.Label}", Width = 580, Height = 410, MinWidth = 390, MinHeight = 300,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var save = new Button { Content = "Save notes", Classes = { "accent" } };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var buttons = new StackPanel
        {
            Spacing = 8, Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancel, save },
        };
        var form = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto,Auto"), RowSpacing = 14, Margin = new Thickness(18), Children = { editor, notice, buttons },
        };
        Grid.SetRow(notice, 1);
        Grid.SetRow(buttons, 2);
        dialog.Content = form;
        var saving = false;
        dialog.Closing += (_, e) => { if (saving) e.Cancel = true; };
        cancel.Click += (_, _) => dialog.Close(false);
        save.Click += async (_, _) =>
        {
            if (saving) return;
            saving = true;
            form.IsEnabled = false;
            try
            {
                await OperateAsync("set-notes", new() { ["slideId"] = part.Key, ["markdown"] = editor.Text ?? "" });
                saving = false;
                dialog.Close(true);
            }
            catch (Exception ex)
            {
                notice.Text = ex is ArtifactConflictException ? "The deck changed. Copy your notes before reloading." : ex.Message;
                saving = false;
                form.IsEnabled = true;
            }
        };
        if (await dialog.ShowDialog<bool>(this)) await OpenAsync(view.Folder, part.Key);
    }

    private async Task PresentAsync(Part part, bool presenter = false)
    {
        if (_dirty || _view is not { TypeId: "slides" } view || !_canEdit) return;
        await CheckPlaceAsync(_host.ArtifactPlaces, view);
        var show = await Task.Run(() => _rpc.PresentStart(new(_epoch, view.Token)));
        if (show.Status != "ok" || show.ShowId is not { } id)
            throw new InvalidOperationException(show.Error ?? $"Could not present the deck ({show.Status}).");
        try
        {
            if (_views.FindAudienceSnapshot(id) is not { } snapshot || snapshot.OwnerViewToken != view.Token || snapshot.Revision != view.Revision)
                throw new InvalidOperationException("The deck changed. Reload it before presenting.");
            var pages = AudiencePage.Freeze(snapshot, show);
            if (presenter)
                await new SlidePresenter(pages, snapshot, show.Slides!, part.Key).ShowDialog(this);
            else await new SlidePresentation(pages, snapshot, part.Key).ShowDialog(this);
        }
        finally { await _rpc.PresentStopAsync(new(_epoch, id)); }
    }
}
