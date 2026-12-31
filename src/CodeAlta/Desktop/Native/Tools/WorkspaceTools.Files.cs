using Avalonia.Controls;
using Avalonia.Input;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Native;

internal sealed record FileEntry(string Path, string Name, bool Folder, ProjectFileSearchMatch? Match = null)
{
    public string Mark => Folder ? "›" : Match is null ? "" : $"{Match.Line}";

    internal (int Start, int End) Selection(string text)
    {
        if (Match is null) return (0, 0);
        var offset = 0;
        for (var line = 1; line < Match.Line; line++)
        {
            var end = text.AsSpan(offset).IndexOfAny('\n', '\r');
            if (end < 0) return (text.Length, text.Length);
            offset += end + 1;
            if (offset < text.Length && text[offset - 1] == '\r' && text[offset] == '\n') offset++;
        }
        var start = Math.Min(text.Length, offset + Match.Column - 1);
        return (start, Math.Min(text.Length, start + Match.Length));
    }
}

/// <summary>One open text file. Only a successful save advances the expected on-disk revision.</summary>
internal sealed class FileDraft(string projectId, ProjectFileReadResponse read)
{
    private string _saved = read.Content!;
    private string _revision = read.Revision!;

    internal string ProjectId => projectId;
    internal string Path => read.Path!;
    internal bool ReadOnly => read.ReadOnly;
    internal string? Encoding => read.Encoding;
    internal string Text { get; set; } = read.Content!;
    internal bool Saving { get; private set; }
    internal bool Modified => _saved != Text;

    internal string NewLine
    {
        get
        {
            var index = _saved.AsSpan().IndexOfAny('\r', '\n');
            if (index < 0) return Environment.NewLine;
            if (_saved[index] == '\n') return "\n";
            return index + 1 < _saved.Length && _saved[index + 1] == '\n' ? "\r\n" : "\r";
        }
    }

    internal async Task<string> SaveAsync(ProjectFilesService service, string epoch, CancellationToken token)
    {
        if (Saving || ReadOnly) return "unavailable";
        var content = Text;
        Saving = true;
        try
        {
            var result = await service.WriteAsync(new(epoch, ProjectId, Path, content, _revision, Overwrite: false), token);
            if (result.Status == "ok")
            {
                _saved = content;
                _revision = result.Revision!;
            }
            return result.Status;
        }
        finally
        {
            Saving = false;
        }
    }
}

internal sealed partial class WorkspaceTools
{
    private readonly Dictionary<(string Project, string Path), FileDraft> _drafts = [];
    private FileDraft? _document;
    private string _folder = string.Empty;
    private bool _confirmReload;

    private void InitializeFiles()
    {
        RefreshFiles.Click += (_, _) => ShowFolder(_folder);
        Up.Click += (_, _) => ShowFolder(_folder[..Math.Max(0, _folder.LastIndexOf('/'))]);
        Search.Click += (_, _) => FindText();
        Query.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; FindText(); }
        };
        Entries.SelectionChanged += (_, _) =>
        {
            if (Entries.SelectedItem is not FileEntry entry) return;
            if (entry.Folder) ShowFolder(entry.Path);
            else ReadFile(entry);
        };
        DraftPicker.SelectionChanged += (_, _) =>
        {
            if (DraftPicker.SelectedItem is not string path) return;
            DraftPicker.SelectedIndex = -1;
            ReadFile(new(path, path, false));
        };
        Editor.TextChanging += (_, _) =>
        {
            if (_document is null) return;
            _document.Text = Editor.Text ?? string.Empty;
            TrackDraft(_document);
        };
        Editor.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.S && e.KeyModifiers is KeyModifiers.Control or KeyModifiers.Meta)
            {
                e.Handled = true;
                await SaveAsync();
            }
        };
        Save.Click += async (_, _) => await SaveAsync();
        Reload.Click += (_, _) =>
        {
            if (_document is null || _document.Saving) return;
            if (_document.Modified && !_confirmReload)
            {
                _confirmReload = true;
                Reload.Content = "Discard edits?";
                return;
            }
            ReadFile(new(_document.Path, _document.Path, false), reload: true);
        };
        CreateFile.Click += async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(NewName.Text)) return;
            var project = _fileScope;
            var path = InFolder(NewName.Text);
            CreateFile.IsEnabled = false;
            try
            {
                var response = await _files.CreateAsync(new(_epoch, project, path, false), _lifetime.Token);
                if (project != _fileScope || Tools.SelectedIndex != 0) return;
                if (response.Status != "ok") { FileStatus.Text = $"Cannot create file ({response.Status})."; return; }
                NewName.Text = null;
                ShowFolder(_folder);
                ReadFile(new(response.Path!, response.Path!, false));
            }
            catch (Exception) { FileStatus.Text = "Could not create the file."; }
            finally { CreateFile.IsEnabled = true; }
        };
    }

    private string InFolder(string name) => _folder.Length == 0 ? name : $"{_folder}/{name}";

    private void ResetFiles()
    {
        _folder = string.Empty;
        _document = null;
        Query.Text = NewName.Text = Editor.Text = null;
        Editor.IsReadOnly = true;
        Entries.ItemsSource = null;
        UpdateDraftPicker();
        UpdateDocument();
    }

    private void ShowFolder(string folder)
    {
        _selection.Cancel();
        _ = _listing.RunAsync(FileStatus, async token =>
        {
            FileStatus.Text = "Reading folder…";
            var response = await _files.ListAsync(new(_epoch, _fileScope, [new(folder, null)], false), token);
            token.ThrowIfCancellationRequested();
            var listing = response.Folders.FirstOrDefault();
            if (listing is not { Status: "ok" })
            {
                FileStatus.Text = $"Cannot list this folder ({listing?.Status ?? response.Status}).";
                return;
            }
            _folder = listing.Path;
            Up.IsEnabled = _folder.Length > 0;
            FolderName.Text = _folder.Length > 0 ? _folder : "Project";
            Entries.ItemsSource = listing.Entries.Select(item => new FileEntry(InFolder(item.Name), item.Name, item.Directory)).ToArray();
            FileStatus.Text = listing.Truncated ? "Showing the first 5,000 items."
                : listing.Entries.Count == 1 ? "1 item" : $"{listing.Entries.Count} items";
        });
    }

    private void FindText()
    {
        if (string.IsNullOrEmpty(Query.Text)) { ShowFolder(_folder); return; }
        _ = _listing.RunAsync(FileStatus, async token =>
        {
            FileStatus.Text = "Searching…";
            var entries = new List<FileEntry>();
            var request = new ProjectFileSearchRequest(_epoch, _fileScope, Query.Text, false, false, false, null, null);
            await foreach (var result in _files.SearchAsync(request, token))
            {
                token.ThrowIfCancellationRequested();
                if (result.Path is { } path && result.Matches is { } matches)
                    entries.AddRange(matches.Select(match => new FileEntry(path, $"{path}  {match.Text}", false, match)));
                if (result.Kind != "done") continue;
                FolderName.Text = "Results";
                Entries.ItemsSource = entries;
                var matchesFound = entries.Count == 1 ? "1 match" : $"{entries.Count} matches";
                FileStatus.Text = result.Status != "ok" ? $"Search failed ({result.Status})."
                    : $"{matchesFound} in {FileCount(result.Files)}" + (result.Truncated ? " (truncated)" : "");
            }
        });
    }

    private void ReadFile(FileEntry entry, bool reload = false)
    {
        var before = _document?.Text;
        _ = _selection.RunAsync(FileStatus, async token =>
        {
            if (reload || !_drafts.TryGetValue((_fileScope, entry.Path), out var draft))
            {
                var read = await _files.ReadAsync(new(_epoch, _fileScope, entry.Path, reload), token);
                token.ThrowIfCancellationRequested();
                if (read.Status != "ok") { FileStatus.Text = $"Cannot read {entry.Path} ({read.Status})."; return; }
                if (reload && (_document?.Text != before || _document?.Saving == true)) return;
                if (reload && _drafts.Remove((_fileScope, entry.Path))) UpdateDraftPicker();
                draft = new(_fileScope, read);
            }
            _document = null;
            Editor.IsUndoEnabled = false;
            Editor.NewLine = draft.NewLine;
            Editor.Text = draft.Text;
            Editor.IsUndoEnabled = true;
            Editor.IsReadOnly = draft.ReadOnly;
            _document = draft;
            UpdateDocument();
            var (start, end) = entry.Selection(draft.Text);
            Editor.CaretIndex = end;
            Editor.SelectionStart = start;
            Editor.SelectionEnd = end;
            FileStatus.Text = draft.ReadOnly ? "Read-only" : draft.Encoding;
            Editor.Focus();
        });
    }

    private void TrackDraft(FileDraft draft)
    {
        var key = (draft.ProjectId, draft.Path);
        bool changed = draft.Modified || draft.Saving ? _drafts.TryAdd(key, draft) : _drafts.Remove(key);
        if (changed) UpdateDraftPicker();
        if (draft == _document) UpdateDocument();
    }

    private void UpdateDraftPicker()
    {
        var paths = _drafts.Keys.Where(key => key.Project == _fileScope).Select(key => key.Path).ToArray();
        DraftPicker.ItemsSource = paths;
        DraftPicker.PlaceholderText = $"Unsaved ({paths.Length})";
        DraftPicker.IsVisible = paths.Length > 0;
    }

    private void UpdateDocument()
    {
        _confirmReload = false;
        Reload.Content = "Reload";
        Reload.IsEnabled = _document is { Saving: false };
        Save.IsEnabled = _document is { ReadOnly: false, Modified: true, Saving: false };
        DocumentPath.Text = _document is null ? "Choose a file" : (_document.Modified ? "●  " : "") + _document.Path;
    }

    private async Task SaveAsync()
    {
        if (!Save.IsEnabled || _document is not { } draft) return;
        try
        {
            var save = draft.SaveAsync(_files, _epoch, _lifetime.Token);
            UpdateDocument();
            var outcome = await save;
            if (draft != _document) return;
            FileStatus.Text = outcome switch
            {
                "ok" => "Saved",
                "conflict" => "File changed on disk. Copy your edits before reloading.",
                _ => $"Cannot save {draft.Path} ({outcome}).",
            };
        }
        catch (Exception) { FileStatus.Text = "Save failed. Your edits are still open."; }
        finally { TrackDraft(draft); }
    }
}
