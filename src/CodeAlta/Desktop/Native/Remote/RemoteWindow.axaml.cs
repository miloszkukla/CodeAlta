using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using CodeAlta.Desktop.Fleet;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Fleet.NodeApi;
using CodeAlta.Fleet.Protocol;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Desktop.Native;

internal sealed record RemoteRow(string? Id, string Name, string Detail = "")
{
    public override string ToString() => Name;
}

internal sealed partial class RemoteWindow : Window
{
    private readonly NativeRemote _remote;
    private readonly CancellationTokenSource _closed;
    private readonly List<string> _attachments = [];
    private readonly HashSet<Task> _pending = [];
    private CancellationTokenSource? _watch;
    private Task? _shutdown;
    private RemoteSessionHost? _machine;
    private RemoteConversation? _conversation;
    private MachineNewSessionChoices? _choices;
    private NativeRequest? _request;
    private int _limit;
    private bool _changing;
    private bool _working;
    private string Epoch => _remote.Epoch;
    private MachinesService Service => _remote.Machines;
    private CancellationToken Token { get; }
    private bool HasDraft => !string.IsNullOrWhiteSpace(Prompt.Text) || _attachments.Count != 0;
    internal bool ShuttingDown => Token.IsCancellationRequested;
    internal bool HasUnsavedChanges => HasDraft || _working;

    internal RemoteWindow(NativeRemote remote)
    {
        _remote = remote;
        _closed = CancellationTokenSource.CreateLinkedTokenSource(remote.Stopping);
        Token = _closed.Token;
        InitializeComponent();
        Opened += (_, _) => _ = TrackAsync(StartAsync());
        Closing += (_, args) =>
        {
            if (Token.IsCancellationRequested || args.CloseReason is WindowCloseReason.OwnerWindowClosing or WindowCloseReason.ApplicationShutdown) return;
            args.Cancel = true;
            if (HasUnsavedChanges) Notice.Text = _working ? "Wait for the current operation to finish." : "Send or clear the unsent prompt before closing.";
            else _ = ShutDownAsync();
        };
        Closed += (_, _) => { _closed.Cancel(); _closed.Dispose(); _link = null; };
        Prompt.TextChanged += (_, _) => UpdateActions();
        PairLink.TextChanged += (_, _) => { Preview.IsVisible = false; _preview = null; };
    }

    // The owner closes its panes before disposing the shared fleet. In particular an async
    // iterator can still own the next display read after the user switches sessions.
    private async Task TrackAsync(Task task)
    {
        _pending.Add(task);
        try { await task; }
        finally { _pending.Remove(task); }
    }

    internal Task ShutDownAsync() => _shutdown ??= CloseViewerAsync();

    private async Task CloseViewerAsync()
    {
        Sections.IsEnabled = false;
        // Never re-enter the native Closing callback.
        await Task.Yield();
        if (!IsVisible) return;
        var cancel = _closed.CancelAsync();
        foreach (var dialog in OwnedWindows.ToArray())
        {
            if (dialog is LibraryWindow library) library.Finish();
            else dialog.Close();
        }
        await cancel;
        await Task.WhenAll(_pending.ToArray());
        if (IsVisible) Close();
    }

    private async Task StartAsync()
    {
        try
        {
            await _remote.Ready.WaitAsync(Token);
            Sections.IsEnabled = true;
            Notice.Text = "";
            Reload();
            ReloadLocal();
            await ReloadServersAsync();
            await foreach (var _ in Service.WatchAsync(new(Epoch), Token))
            {
                Reload();
                ReloadLocal();
            }
        }
        catch (OperationCanceledException) when (Token.IsCancellationRequested) { }
        catch (Exception) { Notice.Text = "Could not load machine connections. Reopen this window to retry."; }
    }

    private Task RunAsync(Func<Task> action) => TrackAsync(RunOperationAsync(action));

    private async Task RunOperationAsync(Func<Task> action)
    {
        if (_working || Token.IsCancellationRequested) return;
        _working = true;
        UpdateActions();
        try { await action(); }
        catch (OperationCanceledException) when (Token.IsCancellationRequested) { }
        catch (FleetException error) { Notice.Text = Failure(error.Error.Code); }
        catch (Exception) { Notice.Text = "Could not complete the request. Check the connection and permissions."; }
        finally
        {
            _working = false;
            UpdateActions();
        }
    }

    private static string Failure(string? status) => status switch
    {
        "not_allowed" or "forbidden" => "This device does not have permission for that action.",
        "invalid_link" => "Check the complete pairing link and try again.",
        "expired" or "link_refused" => "The pairing link is no longer valid. Create another on the other computer.",
        "invalid_url" => "Check the server address.",
        "machine_offline" or "unreachable" => "Machine unavailable. Check its connection and refresh before retrying.",
        _ => $"Request failed ({status ?? "unknown"}).",
    };

    private void DoneClick(object? sender, RoutedEventArgs e) => Close();

    private void RefreshClick(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        await _remote.Ready.WaitAsync(Token);
        Service.Refresh(new(Epoch));
        Reload();
        ReloadLocal();
        await ReloadServersAsync();
        Notice.Text = "Refresh requested.";
    });

    private static void Populate(SelectingItemsControl list, RemoteRow[] rows, string? id)
    {
        if (list.ItemsSource is not RemoteRow[] current || !current.SequenceEqual(rows)) list.ItemsSource = rows;
        list.SelectedItem = rows.FirstOrDefault(row => row.Id == id);
    }

    private static string? SelectedId(SelectingItemsControl list) => (list.SelectedItem as RemoteRow)?.Id;

    private void Reload(string? selectMachine = null)
    {
        var rows = Service.List(new(Epoch)).Machines;
        var id = selectMachine ?? _machine?.Machine.DeviceId;
        if (!HasDraft && !rows.Any(m => m.Id == id)) id = rows.FirstOrDefault()?.Id;
        var view = rows.FirstOrDefault(m => m.Id == id);
        var host = id is null ? null : _remote.Startup.Fleet.Find(id);
        var changed = !ReferenceEquals(_machine, host);
        if (changed && HasDraft)
        {
            // A forgotten or replaced machine must never inherit an unsent prompt.
            Notice.Text = "The selected machine changed. Copy or clear the prompt before switching.";
            Send.IsEnabled = false;
            return;
        }
        _machine = host;
        _changing = true;
        try
        {
            Populate(Machines, [.. rows.Select(m => new RemoteRow(m.Id, m.Name, $"{m.State} · {m.Sessions} sessions"))], id);
            Empty.IsVisible = rows.Length == 0;
            Forget.IsVisible = view?.Paired == true;
            MachineInfo.Text = view is null ? "Choose a paired machine to browse its projects and sessions."
                : string.Join(" · ", new[] { view.Name, view.Os, view.Channel, view.State, view.Problem, view.Words }.Where(v => !string.IsNullOrWhiteSpace(v)));
            var info = host?.Listing.Info;
            var choices = info is null ? null : MachinesService.Choices(info, null);
            var project = changed ? null : SelectedId(Projects);
            // Do not turn a draft addressed to a removed project into a global session.
            if (!HasDraft) Populate(Projects, [new(null, "All projects"), .. (choices?.Projects ?? []).Select(p => new RemoteRow(p.Id, p.Name))], project);
            if (Projects.SelectedIndex < 0 && !HasDraft) Projects.SelectedIndex = 0;
            if (changed || _choices is null || !HasDraft && info is not null && _choices.Providers.Length != choices!.Providers.Length)
            {
                _choices = choices;
                var selected = choices?.Providers.FirstOrDefault(p => p.IsDefault) ?? choices?.Providers.FirstOrDefault();
                Populate(Provider, [.. (choices?.Providers ?? []).Select(p => new RemoteRow(p.Key, p.Name))], selected?.Key);
                PopulateModels();
            }
            PopulateSessions(changed ? null : _conversation?.Id);
        }
        finally { _changing = false; }
        if (changed) Open(null);
        else if (_conversation is not null && _watch is null && host?.State == RemoteMachineState.Online) Watch();
        UpdateActions();
    }

    private void PopulateSessions(string? id)
    {
        var project = SelectedId(Projects);
        var rows = (_machine?.Listing.Sessions ?? []).Where(s => s.State != "archived" && (project is null || s.ProjectId == project))
            .Select(s => new RemoteRow(s.Id, string.IsNullOrWhiteSpace(s.Title) ? "Untitled session" : s.Title,
                $"{s.State} · {s.ProviderKey} · {s.UpdatedAt.ToLocalTime():g}"));
        Populate(Sessions, [.. rows], id);
    }

    private void ChooseMachine(object? sender, SelectionChangedEventArgs e)
    {
        if (!_changing && SelectedId(Machines) is { } id) Reload(id);
    }

    private void ChooseProject(object? sender, SelectionChangedEventArgs e)
    {
        if (_changing) return;
        _changing = true;
        PopulateSessions(null);
        _changing = false;
        Open(null);
    }

    private void ChooseSession(object? sender, SelectionChangedEventArgs e)
    {
        if (!_changing && SelectedId(Sessions) is { } id) Open(id);
    }

    private void NewClick(object? sender, RoutedEventArgs e)
    {
        Sessions.SelectedItem = null;
        Open(null);
    }

    private void ChooseProvider(object? sender, SelectionChangedEventArgs e)
    {
        if (!_changing) PopulateModels();
    }

    private void PopulateModels()
    {
        var provider = _choices?.Providers.FirstOrDefault(p => p.Key == SelectedId(Provider));
        Populate(Model, [new(null, "Default model"), .. (provider?.Models ?? []).Select(m => new RemoteRow(m.Id, m.Name))], provider?.DefaultModelId);
        if (Model.SelectedIndex < 0) Model.SelectedIndex = 0;
    }

    private void UpdateActions()
    {
        var online = _machine is { State: RemoteMachineState.Online } host && ReferenceEquals(host, _remote.Startup.Fleet.Find(host.Machine.DeviceId));
        var canStart = _machine?.Listing.Info?.Permissions.Contains("start") == true;
        var canSend = online && (_conversation?.CanDrive ?? canStart);
        var dirty = HasDraft;
        Navigation.IsEnabled = Forget.IsEnabled = !dirty && !_working;
        NewSession.IsEnabled = online && canStart;
        ServerControls.IsEnabled = Pairing.IsEnabled = LocalControls.IsEnabled = !_working;
        DraftChoices.IsVisible = _conversation is null;
        DraftChoices.IsEnabled = !_working && canSend;
        Prompt.IsReadOnly = _working || !canSend && !dirty;
        ClearDraft.IsEnabled = dirty && !_working;
        Attach.IsEnabled = !_working && canSend && _choices?.Attachments == true;
        Send.IsEnabled = !_working && canSend && dirty;
        Stop.IsEnabled = !_working && online;
        Files.Text = string.Join(", ", _attachments.Select(Path.GetFileName));
        var summary = _machine?.Listing.Sessions.FirstOrDefault(s => s.Id == _conversation?.Id);
        Heading.Text = _conversation is null ? "New remote session" : summary?.Title ?? "Remote session";
        Destination.Text = !online ? "Select an online machine." : !canSend ? "Read-only access"
            : _conversation is null ? $"Start on {_machine!.Machine.Name} · { (SelectedId(Projects) is null ? "No project" : Projects.SelectedItem) }"
            : $"{summary?.ProviderKey} · {summary?.ModelId} · {summary?.State}";
    }

    private void AttachClick(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        var files = await StorageProvider.OpenFilePickerAsync(new() { Title = "Send files to the remote machine", AllowMultiple = true }).WaitAsync(Token);
        foreach (var item in files)
            if (item.TryGetLocalPath() is { } path && !_attachments.Contains(path)) _attachments.Add(path);
    });

    private void ClearClick(object? sender, RoutedEventArgs e)
    {
        Clear();
        Reload();
    }

    private void Clear()
    {
        Prompt.Text = "";
        _attachments.Clear();
        UpdateActions();
    }

    private void SendClick(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        if (_machine is not { } machine || !HasDraft) return;
        var text = Prompt.Text ?? "";
        Notice.Text = "Sending…";
        if (_conversation is null)
        {
            var files = await NativeSessions.ReadAttachmentsAsync(_attachments, Token);
            var request = new MachineNewSessionRequest(Epoch, machine.Machine.DeviceId, Guid.NewGuid().ToString("N"),
                SelectedId(Projects), text, SelectedId(Provider), SelectedId(Model))
            {
                Images = files.Count == 0 ? null : [.. files.Select(f => new SessionPromptImage(f.Title, f.MediaType, f.Base64))],
            };
            var created = await Service.NewSessionAsync(request, Token);
            var accepted = created.Status is "ok" or FleetSeatStatuses.Queued or FleetBudgetCommandStatuses.Held;
            if (accepted) Clear();
            if (created.SessionId is { } id)
            {
                _changing = true;
                PopulateSessions(id);
                _changing = false;
                Open(id);
            }
            Notice.Text = !accepted ? Failure(created.Status) : created.Status == "ok" ? "Session created." : $"Prompt {created.Status}.";
        }
        else
        {
            var result = await _conversation.SendAsync(text, _attachments, Token);
            if (result.Outcome != OwnedSessionCommandOutcome.Completed)
            {
                Notice.Text = Failure(result.Code);
                return;
            }
            Clear();
            Notice.Text = result.Code is null ? "Prompt sent." : $"Prompt {result.Code}.";
        }
    });

    private void StopClick(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        if (_conversation is null) return;
        var result = await _conversation.StopAsync(Token);
        Notice.Text = result.Outcome == OwnedSessionCommandOutcome.Completed ? "Stop requested." : Failure(result.Code);
    });
}
