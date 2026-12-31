using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CodeAlta.Artifacts;
using CodeAlta.Desktop.Artifacts;
using CodeAlta.Desktop.Rpc;
using CodeAlta.LiveTool;
using CodeAlta.Orchestration.Hosting;

namespace CodeAlta.Desktop.Native;

/// <summary>Project catalog, editable local sources and exports. Browser previews use the isolated artifact server.</summary>
internal sealed partial class ArtifactWindow : Window
{
    private readonly CodeAltaHost _host = null!;
    private readonly NativeProject _project = null!;
    private readonly string _epoch = "";
    private readonly ArtifactsService _rpc = null!;
    private readonly DesktopArtifactViews _views = null!;
    private readonly DispatcherTimer _delay = new() { Interval = TimeSpan.FromMilliseconds(220) };
    private IReadOnlyList<ArtifactCatalogItem> _items = [];
    private ArtifactViewOpened? _view;
    private bool _busy;
    private bool _discard;
    private bool _dirty;
    private bool _binding;
    private string _saved = "";

    public ArtifactWindow() => InitializeComponent();

    internal ArtifactWindow(CodeAltaHost host, NativeProject project, string epoch, AltaCommandDispatcher commands, Func<string, Task>? preview = null) : this()
    {
        (_host, _project, _epoch) = (host, project, epoch);
        var secret = new Lazy<byte[]>(() => ArtifactOriginSecret.LoadOrCreate(host.CatalogOptions.GlobalRoot));
        _views = new DesktopArtifactViews(() => secret.Value);
        _rpc = new ArtifactsService(host.Artifacts, host.ArtifactPlaces, _views, epoch, browser: host.ArtifactBrowser)
        {
            Projects = host.ProjectCatalog,
            Fonts = host.ArtifactFonts,
            RunAlta = async (args, stdin, token) =>
            {
                var response = await commands.InvokeAsync(args, stdin: stdin, caller: AltaCallerIdentity.Host, cancellationToken: token).ConfigureAwait(false);
                return (response.ExitCode, response.Stdout, response.Stderr);
            },
            ChooseSavePath = ChooseAsync,
        };
        Title = $"Artifacts · {project.Name}";
        Done.Click += (_, _) => Close();
        ProjectLabel.Text = project.Name;
        Opened += (_, _) => _ = RunAsync(LoadAsync);
        Search.TextChanging += (_, _) => Filter();
        Refresh.Click += (_, _) => _ = RunAsync(LoadAsync);
        OpenFolder.Click += (_, _) => _ = RunAsync(async () =>
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new() { Title = "Open artifact folder" });
            if (folders.FirstOrDefault()?.TryGetLocalPath() is { } folder && await CanLeaveAsync()) await OpenAsync(folder);
        });
        Create.Click += (_, _) => _ = RunAsync(CreateAsync);
        Reload.Click += (_, _) => _ = RunAsync(async () =>
        {
            if (_view is { } view && await CanLeaveAsync()) await OpenAsync(view.Folder, _part?.Key);
        });
        Sources.SelectionChanged += (_, _) =>
        {
            if (_binding || Sources.SelectedItem is not Part part || part == _part) return;
            Select(_part);
            _ = RunAsync(async () => { if (await CanLeaveAsync()) await LoadPartAsync(part); });
        };
        Editor.TextChanging += (_, _) =>
        {
            if (_binding) return;
            SetDirty(Editor.Text != _saved);
            _delay.Stop();
            _delay.Start();
        };
        _delay.Tick += (_, _) => Render();
        ShowPreview.IsCheckedChanged += (_, _) =>
        {
            PreviewArea.IsVisible = Splitter.IsVisible = ShowPreview.IsChecked == true;
            Columns.ColumnDefinitions = new ColumnDefinitions(PreviewArea.IsVisible ? "*,10,*" : "*,0,0");
            Render();
        };
        Rename.Click += (_, _) => _ = RunAsync(RenameAsync);
        Save.Click += (_, _) => _ = RunAsync(SaveAsync);
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.S && e.KeyModifiers is KeyModifiers.Control or KeyModifiers.Meta && Save.IsEnabled)
            {
                e.Handled = true;
                _ = RunAsync(SaveAsync);
            }
        };
        OpenHere.IsVisible = preview is not null;
        OpenHere.Click += (_, _) => _ = RunAsync(() => BrowseAsync(preview));
        Browse.Click += (_, _) => _ = RunAsync(() => BrowseAsync(null));
        Export.Click += (_, _) => _ = RunAsync(ExportAsync);
        Closing += (_, e) =>
        {
            if (_discard) return;
            if (!_dirty && !_busy) return;
            e.Cancel = true;
            if (!_busy) _ = RunAsync(async () =>
            {
                if (!await CanLeaveAsync()) return;
                _discard = true;
                Close();
            });
        };
        Closed += (_, _) =>
        {
            _delay.Stop();
            ReleaseView();
        };
    }

    private void ReleaseView()
    {
        if (_view is { } view) _rpc.Close(new(_epoch, view.Token));
        _view = null;
    }

    private async Task RunAsync(Func<Task> work)
    {
        if (_busy) return;
        _busy = true;
        Surface.IsEnabled = false;
        try { await work(); }
        catch (ArtifactConflictException) { Message.Text = "The artifact changed elsewhere. Copy your edits before reloading the latest version."; }
        catch (Exception ex) { Message.Text = ex.Message; }
        finally
        {
            Surface.IsEnabled = true;
            _busy = false;
        }
    }

    private async Task<bool> CanLeaveAsync()
    {
        if (!_dirty) return true;
        var dialog = new Window
        {
            Title = "Unsaved changes", Width = 420, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, CanResize = false,
        };
        var cancel = new Button { Content = "Keep editing", IsCancel = true };
        var discard = new Button { Content = "Discard changes" };
        cancel.Click += (_, _) => dialog.Close(false);
        discard.Click += (_, _) => dialog.Close(true);
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(22), Spacing = 18,
            Children =
            {
                new TextBlock { Text = $"Discard unsaved changes to {_part}?", TextWrapping = TextWrapping.Wrap },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { cancel, discard } },
            },
        };
        return await dialog.ShowDialog<bool>(this);
    }

    private void SetDirty(bool value)
    {
        _dirty = value;
        Save.IsEnabled = value && !Editor.IsReadOnly;
        Export.IsEnabled = !value && Formats.SelectedIndex >= 0;
        OpenHere.IsEnabled = Browse.IsEnabled = !value && _view?.FromOutside != true;
        Rename.IsEnabled = _canEdit && !value;
        foreach (var button in Actions.Children.OfType<Button>()) button.IsEnabled = !value;
        Message.Text = value ? "Unsaved changes · Save before using artifact operations, opening in the browser or exporting."
            : Editor.IsReadOnly ? "Read-only · Static preview" : "Up to date";
    }

    private sealed record ArtifactTemplate(string Id, string Name, string? Input = null)
    {
        public override string ToString() => Name;
    }

    private async Task LoadAsync()
    {
        var templates = new List<ArtifactTemplate>();
        foreach (var type in _rpc.Types(new(_epoch, _project.Folder, _project.SpaceId)).Types)
        {
            templates.Add(new(type.Id, type.Name));
            if (type.Id == "design-system")
            {
                templates.Add(new(type.Id, "Design · Swiss editorial", """{"preset":"swiss-editorial"}"""));
                templates.Add(new(type.Id, "Design · Technical dark", """{"preset":"technical-dark"}"""));
            }
            if (type.Id != "page") continue;
            templates.Add(new(type.Id, "Markdown document", """{"format":"markdown"}"""));
            templates.Add(new(type.Id, "Graphic · SVG", new JsonObject { ["content"] = ArtifactPreview.GraphicTemplate }.ToJsonString()));
        }
        Types.ItemsSource = templates;
        Types.SelectedIndex = 0;
        Create.IsEnabled = templates.Count > 0;
        _host.ArtifactCatalog.Invalidate();
        var result = await _host.ArtifactCatalog.QueryAsync(new ArtifactCatalogQuery { ProjectId = _project.Id });
        _items = result?.Items ?? [];
        // Artifact projects are indexed under their parent repository. Include the current project itself.
        if (File.Exists(Path.Combine(_project.Folder, ArtifactManifest.FileName)) &&
            ArtifactService.ReadManifest(_project.Folder).Manifest is { } own &&
            !_items.Any(item => item.LocalPath == _project.Folder))
        {
            _items = [new ArtifactCatalogItem
            {
                LocationKey = _project.Folder, LocalPath = _project.Folder, Title = own.Card?.Title ?? _project.Name,
                Description = own.Card?.Description, Type = own.Type, Stamp = "",
            }, .. _items];
        }
        Filter();
        if (!_dirty) Message.Text = result is null ? "Catalog unavailable. Open an artifact folder directly."
            : result.Truncated ? "Showing the first 200 results." : "Catalog refreshed.";
    }

    private void Filter()
    {
        Catalog.Children.Clear();
        var filter = Search.Text?.Trim() ?? "";
        foreach (var item in _items)
        {
            if (item.LocalPath is not { } path) continue;
            var label = item.Title ?? Path.GetFileName(path);
            if (!$"{label} {item.Type} {item.Description}".Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
            var button = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = new StackPanel
                {
                    Spacing = 2,
                    Children =
                    {
                        new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis },
                        new TextBlock { Text = $"{item.Type} · {item.Scope}", Classes = { "muted" }, TextTrimming = TextTrimming.CharacterEllipsis },
                    },
                },
            };
            button.Classes.Add(path == _view?.Folder ? "chosen" : "flat");
            ToolTip.SetTip(button, path);
            button.Click += (_, _) => _ = RunAsync(async () => { if (await CanLeaveAsync()) await OpenAsync(path); });
            Catalog.Children.Add(button);
        }
        if (Catalog.Children.Count == 0) Catalog.Children.Add(new TextBlock { Text = "No matching artifacts", Classes = { "muted" } });
    }

    private async Task RenameAsync()
    {
        if (_dirty || !_canEdit || _view is not { } view) return;
        var title = new TextBox { Text = view.Title, PlaceholderText = "Title", MaxLength = ArtifactCard.MaximumTitleLength };
        var description = new TextBox { Text = view.Description, PlaceholderText = "Description", MaxLength = ArtifactCard.MaximumDescriptionLength };
        var dialog = new Window
        {
            Title = "Edit artifact details", Width = 430, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var save = new Button { Content = "Update", IsDefault = true, Classes = { "accent" } };
        cancel.Click += (_, _) => dialog.Close(false);
        save.Click += (_, _) => { if (!string.IsNullOrWhiteSpace(title.Text)) dialog.Close(true); };
        dialog.Content = new StackPanel
        {
            Spacing = 12, Margin = new Thickness(20),
            Children =
            {
                title, description,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { cancel, save } },
            },
        };
        if (!await dialog.ShowDialog<bool>(this)) return;
        await CheckPlaceAsync(_host.ArtifactPlaces, view);
        var name = title.Text!.Trim();
        var summary = string.IsNullOrWhiteSpace(description.Text) ? null : description.Text.Trim();
        await _host.Artifacts.InSpace(_project.SpaceId).UpdateCardAsync(view.Folder,
            card => card with { Title = name, Description = summary }, null, view.Revision, CancellationToken.None);
        await LoadAsync();
        await OpenAsync(view.Folder, _part?.Key);
    }

    private async Task CreateAsync()
    {
        if (Types.SelectedItem is not ArtifactTemplate template || string.IsNullOrWhiteSpace(NewTitle.Text))
            throw new InvalidOperationException("Choose a type and enter a title.");
        if (!await CanLeaveAsync()) return;
        var title = NewTitle.Text.Trim();
        var result = await _rpc.CreateAsync(new(_epoch, _project.Id, template.Id, ArtifactName.FromTitle(title), Title: title, InputJson: template.Input), CancellationToken.None);
        if (result.Folder is null) throw new InvalidOperationException(result.Error ?? $"Could not create artifact ({result.Status}).");
        NewTitle.Text = "";
        Search.Text = "";
        await LoadAsync();
        await OpenAsync(result.Folder);
    }

    private async Task<string?> ChooseAsync(string title, string name, string format, string extension, CancellationToken token) =>
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            token.ThrowIfCancellationRequested();
            var file = await StorageProvider.SaveFilePickerAsync(new()
            {
                Title = title, SuggestedFileName = name, DefaultExtension = extension,
                FileTypeChoices = [new FilePickerFileType(format) { Patterns = ["*." + extension] }],
            });
            return file?.TryGetLocalPath();
        });

    private async Task BrowseAsync(Func<string, Task>? preview)
    {
        if (_dirty || _view is not { } view || view.FromOutside == true) return;
        var response = await _rpc.BrowseAsync(new(_epoch, view.Token), CancellationToken.None);
        if (response.Status != "ok" || response.Url is not { } url)
            throw new InvalidOperationException($"Could not open this artifact ({response.Status}).");
        if (preview is not null) await preview(url);
        else if (!DesktopLinks.Open(url)) throw new InvalidOperationException("The system browser could not be opened.");
    }

    private async Task ExportAsync()
    {
        if (_view is null || _dirty || Formats.SelectedIndex < 0) return;
        var result = await _rpc.ExportAsync(new(_epoch, _view.Token, _formats[Formats.SelectedIndex].Id, false), CancellationToken.None);
        if (result is { Status: "secrets", ExportId: { } exportId })
        {
            await _rpc.ExportDecideAsync(new(_epoch, _view.Token, exportId, false), CancellationToken.None);
            Message.Text = "Export blocked. Remove possible secrets and try again.";
            return;
        }
        Message.Text = result.Status == "ok" ? $"Exported to {result.File}  {string.Join(" ", result.Losses)}" : $"Export {result.Status}";
    }
}
