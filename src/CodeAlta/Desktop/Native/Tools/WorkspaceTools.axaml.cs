using Avalonia.Controls;
using CodeAlta.Catalog.Storage;
using CodeAlta.Catalog.Worktrees;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Desktop.Terminals;
using CodeAlta.Orchestration.Hosting;

namespace CodeAlta.Desktop.Native;

/// <summary>Project tools owned by one native window. A tab change never discards edits or closes a shell.</summary>
internal sealed partial class WorkspaceTools : UserControl
{
    private readonly string _epoch = Guid.NewGuid().ToString("D");
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DiskFolders _folders = new();
    private readonly PendingRead _opening = new();
    private string? _worktree;
    private string _fileScope = string.Empty;
    private readonly PendingRead _listing = new();
    private readonly PendingRead _selection = new();
    private string _projectId = string.Empty;
    private ProjectFilesService _files = null!;
    private ProjectGitService _git = null!;
    private DesktopTerminals? _terminals;
    private TerminalsService _shells = null!;

    public WorkspaceTools()
    {
        InitializeComponent();
        CloseButton.Click += (_, _) => CloseRequested?.Invoke();
        Tools.SelectionChanged += (_, e) =>
        {
            if (e.Source == Tools && _terminals is not null) ShowTab();
        };
        InitializeFiles();
        InitializeGit();
        InitializeTerminal();
    }

    internal event Action? CloseRequested;

    internal bool HasUnsavedChanges => _drafts.Count > 0;
    internal bool HasRunningTerminals => _terminals?.Running > 0;
    internal bool IsTerminalFocused => ConsoleText.IsFocused;

    internal void Open(CodeAltaHost host, string projectId, string tab, NativeSession? session)
    {
        if (_terminals is null)
        {
            _files = new(host.ProjectCatalog, _epoch, host.ProjectFileSearchService, folders: _folders);
            _git = new(host.ProjectCatalog, _epoch) { BusySessions = host.RuntimeService.ListBusySessionFolders };
            _terminals = new(DesktopCommandLine.Version, Path.Combine(host.CatalogOptions.StateRoot, "terminal"))
            {
                Identity = request => host.Identities.ResolveAsync(null, request.ProjectId).GetAwaiter().GetResult().Environment,
            };
            // Select the checkout explicitly. A missing session worktree must never fall back to the project root.
            _shells = new(_terminals, host.ProjectCatalog, _epoch, static (_, _) => Task.FromResult<string?>(null));
        }
        _listing.Cancel();
        _selection.Cancel();
        _refreshShell.Stop();
        Tools.IsVisible = false;
        Place.Text = "Opening…";
        _ = _opening.RunAsync(Place, async token =>
        {
            var (status, root) = await _files.RootAsync(projectId, token);
            token.ThrowIfCancellationRequested();
            if (root is null) { Place.Text = $"Cannot open project ({status})."; return; }
            var directory = session?.ProjectId == projectId ? session.WorkingDirectory : null;
            var (result, checkout) = await Task.Run(() => ResolveCheckout(root, directory), token);
            token.ThrowIfCancellationRequested();
            if (result != GitWorktreeService.Ok) { Place.Text = $"Cannot open worktree ({result})."; return; }
            _worktree = checkout;
            _projectId = projectId;
            Place.Text = checkout ?? root;
            ToolTip.SetTip(Place, Place.Text);
            var scope = checkout is null ? projectId : _folders.Give(checkout).Id;
            if (scope != _fileScope)
            {
                _fileScope = scope;
                ResetFiles();
                CommitMessage.Text = null;
                Shells.ItemsSource = null;
                ConsoleText.Text = null;
            }
            Tools.IsVisible = true;
            var index = tab switch { "Git" => 1, "Terminal" => 2, _ => 0 };
            if (Tools.SelectedIndex != index) Tools.SelectedIndex = index;
            else ShowTab();
        });
    }

    internal static (string Status, string? Folder) ResolveCheckout(string project, string? workingDirectory)
    {
        if (workingDirectory is null || CheckoutPaths.SameFolder(project, workingDirectory)) return (GitWorktreeService.Ok, null);
        return GitWorktreeService.ResolveSessionCheckout(project, workingDirectory);
    }

    private void ShowTab()
    {
        _listing.Cancel();
        _selection.Cancel();
        _refreshShell.Stop();
        switch (Tools.SelectedIndex)
        {
            case 0:
                ShowFolder(_folder);
                break;
            case 1:
                ShowHistory();
                break;
            case 2:
                ShowShells();
                break;
        }
    }

    internal async Task ShutDownAsync()
    {
        _opening.Cancel();
        _listing.Cancel();
        _selection.Cancel();
        _refreshShell.Stop();
        await _lifetime.CancelAsync();
        await _commitOperation;
        if (_terminals is not null) await _terminals.CloseAsync();
    }

    // Browsing another folder, file or project supersedes earlier reads, never a save in progress.
    private sealed class PendingRead
    {
        private CancellationTokenSource? _pending;

        internal void Cancel() => _pending?.Cancel();

        internal async Task RunAsync(TextBlock status, Func<CancellationToken, Task> read)
        {
            Cancel();
            using var next = new CancellationTokenSource();
            _pending = next;
            try
            {
                await read(next.Token);
            }
            catch (OperationCanceledException) when (next.IsCancellationRequested) { }
            catch (Exception)
            {
                if (!next.IsCancellationRequested) status.Text = "Could not load this item. Try refreshing.";
            }
            finally
            {
                if (_pending == next) _pending = null;
            }
        }
    }
}
