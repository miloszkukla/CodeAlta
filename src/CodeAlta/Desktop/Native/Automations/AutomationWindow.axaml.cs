using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Native;

internal sealed record AutomationRow(string Id, string Name, string Scope, string Status);

internal sealed partial class AutomationWindow : Window
{
    private readonly AutomationsService _service;
    private readonly string _epoch;
    private readonly NativeWorkspace _workspace;
    private readonly string? _projectId;
    private readonly CancellationTokenSource _closed = new();
    private AutomationsListResponse? _snapshot;
    private AutomationItem? _current;
    private string? _initial;
    private bool _changing;
    private bool _busy;
    private int _revision;

    internal AutomationWindow(AutomationsService service, string epoch, NativeWorkspace workspace, string? projectId = null)
    {
        (_service, _epoch, _workspace, _projectId) = (service, epoch, workspace, projectId);
        InitializeComponent();
        Done.Click += (_, _) => Close();
        ConfigureEditor();
        Opened += (_, _) => _ = StartAsync();
        Closed += (_, _) => _closed.Cancel();
        Closing += (_, args) =>
        {
            if (args.CloseReason is WindowCloseReason.OwnerWindowClosing or WindowCloseReason.ApplicationShutdown) return;
            if (!_busy && !Dirty) return;
            args.Cancel = true;
            Notice.Text = _busy ? "Wait for the current operation to finish." : "Save or discard your changes before closing.";
        };
        UpdateActions();
    }

    private async Task StartAsync()
    {
        await ActAsync(() => ReloadAsync(null, true));
        try
        {
            await foreach (var _ in _service.WatchAsync(new(_epoch), _closed.Token))
            {
                var revision = _revision;
                var snapshot = await _service.ListAsync(new(_epoch), _closed.Token);
                if (!_busy && revision == _revision && !_closed.IsCancellationRequested)
                {
                    ShowList(snapshot);
                    UpdateActions();
                }
            }
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested) { }
        catch (Exception) { Notice.Text = "Live updates stopped. Reload to see recent runs."; }
    }

    private static void Check(string status, string? message = null)
    {
        if (status != "ok") throw new InvalidOperationException(message ?? $"Automation request failed ({status}).");
    }

    private async Task ActAsync(Func<Task> action)
    {
        if (_busy) return;
        _busy = true;
        ++_revision;
        UpdateActions();
        Notice.Text = "";
        try { await action(); }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested) { }
        catch (Exception ex) { Notice.Text = ex.Message; }
        finally
        {
            _busy = false;
            UpdateActions();
        }
    }

    private async Task ReloadAsync(string? id, bool rescan = false)
    {
        var data = rescan ? await _service.RefreshAsync(new(_epoch), _closed.Token)
            : await _service.ListAsync(new(_epoch), _closed.Token);
        ShowList(data);
        Edit(data.Items.FirstOrDefault(i => i.Id == id) ?? data.Items.FirstOrDefault(i => i.ProjectId == _projectId) ?? data.Items.FirstOrDefault());
    }

    private static string Status(AutomationItem item) => item switch
    {
        { Running: true } => "Running",
        { Problem: not null } => "Needs attention",
        { Enabled: false } => "Disabled",
        { Allowed: false } => "Needs review",
        { NextRunAt: { } next } => $"Next · {next.ToLocalTime():ddd, MMM d HH:mm}",
        { Triggers.Count: 0 } => "Manual",
        _ => "Waiting for events",
    };

    private void ShowList(AutomationsListResponse data)
    {
        Check(data.Status);
        _snapshot = data;
        _changing = true;
        Entries.ItemsSource = data.Items.Select(i => new AutomationRow(i.Id, i.Name, i.ProjectName ?? "Chat", Status(i))).ToList();
        Entries.SelectedIndex = data.Items.ToList().FindIndex(i => i.Id == _current?.Id);
        _changing = false;
        Pause.Content = data.Paused ? "Resume all triggers" : "Pause all triggers";
        Scheduler.Text = data.Paused ? "All triggers paused" : $"{data.Items.Count(i => i.Enabled && i.Allowed)} enabled · {data.Items.Count(i => i.Running)} running";
        ShowActivity();
    }

    private void Selected(object? sender, SelectionChangedEventArgs e)
    {
        if (!_changing && !_busy && Entries.SelectedItem is AutomationRow row)
            Edit(_snapshot?.Items.FirstOrDefault(i => i.Id == row.Id));
    }

    private AutomationItem? Latest => _snapshot?.Items.FirstOrDefault(i => i.Id == _current?.Id);
    private static string Definition(AutomationItem item)
        => JsonSerializer.Serialize(item with { LastRun = null, NextRunAt = null, Running = false, Allowed = false,
            WatchProblem = null, Placement = null }, DesktopJsonContext.Default.AutomationItem);

    private bool Stale => _current is { } item && (Latest is not { } latest || Definition(item) != Definition(latest));

    private void UpdateActions()
    {
        if (_changing) return;
        var ready = !_busy && _snapshot is not null;
        var dirty = Dirty;
        var stale = Stale;
        var saved = ready && _current is not null && !dirty && !stale;
        Entries.IsEnabled = Add.IsEnabled = ready && !dirty;
        Reload.IsEnabled = !_busy && !dirty;
        Pause.IsEnabled = Pages.IsEnabled = ready;
        Discard.IsVisible = dirty || stale;
        Discard.IsEnabled = ready;
        Save.IsEnabled = ready && dirty && !stale;
        Delete.IsVisible = Duplicate.IsVisible = Toggle.IsVisible = _current is not null;
        Delete.IsEnabled = Duplicate.IsEnabled = Toggle.IsEnabled = saved;
        Toggle.Content = _current?.Enabled == true ? "Disable" : "Enable";
        Allow.IsVisible = Latest is { Allowed: false };
        Allow.IsEnabled = saved;
        Team.IsVisible = _service.TeamAutomations is not null && _service.OpenTeamAutomation is not null;
        Team.IsEnabled = ready && !dirty;
        TryTask.IsEnabled = RunNow.IsEnabled = saved && Latest is { Problem: null };
        AddTrigger.IsEnabled = _cards.Count < CodeAlta.Automations.AutomationDefinition.MaximumTriggers;
        NoTriggers.IsVisible = _cards.Count == 0;
        if (stale) Notice.Text = "The saved definition changed. Discard local edits or reload before continuing.";
    }

    private void ReloadClick(object? sender, RoutedEventArgs e) => _ = ActAsync(() => ReloadAsync(_current?.Id, true));
    private void AddClick(object? sender, RoutedEventArgs e) => Edit(null);
    private void DuplicateClick(object? sender, RoutedEventArgs e) => Edit(_current, duplicate: true);
    private void DiscardClick(object? sender, RoutedEventArgs e) => Edit(Latest ?? _snapshot?.Items.FirstOrDefault());

    private void PauseClick(object? sender, RoutedEventArgs e) => _ = ActAsync(async () =>
    {
        var result = _service.SetPaused(new(_epoch, _snapshot?.Paused != true));
        Check(result.Status, result.Message);
        ShowList(await _service.ListAsync(new(_epoch), _closed.Token));
    });

    private async Task ChangedAsync(AutomationMutationResponse response)
    {
        Check(response.Status, response.Message);
        await ReloadAsync(response.Id);
    }

    // The configuration can change outside the window while an editor or confirmation is open.
    // Compare the definition again before sending a command that carries only the automation ID.
    private async Task CheckCurrentAsync()
    {
        if (_current is null) return;
        var allowed = Latest?.Allowed;
        ShowList(await _service.RefreshAsync(new(_epoch), _closed.Token));
        if (Stale || allowed != Latest?.Allowed)
            throw new InvalidOperationException("The saved automation changed. Reload and review it before continuing.");
    }

    private void ToggleClick(object? sender, RoutedEventArgs e) => _ = ActAsync(async () =>
    {
        if (_current is not { } item) return;
        await CheckCurrentAsync();
        await ChangedAsync(await _service.SetEnabledAsync(new(_epoch, item.Id, !item.Enabled), _closed.Token));
    });

    private void AllowClick(object? sender, RoutedEventArgs e) => _ = ActAsync(async () =>
    {
        if (_current is not { } item || !await ConfirmAsync("Allow automatic runs", $"Allow the current triggers of “{item.Name}” to start runs without asking you?")) return;
        await CheckCurrentAsync();
        await ChangedAsync(_service.Allow(new(_epoch, item.Id)));
    });

    private void DeleteClick(object? sender, RoutedEventArgs e) => _ = ActAsync(async () =>
    {
        if (_current is not { } item || !await ConfirmAsync("Delete automation", $"Remove “{item.Name}” from {item.File}?")) return;
        await CheckCurrentAsync();
        await ChangedAsync(await _service.DeleteAsync(new(_epoch, item.Id), _closed.Token));
    });

    private void SaveClick(object? sender, RoutedEventArgs e) => _ = ActAsync(async () =>
    {
        var request = ReadRequest();
        if (request.Automation.Triggers.Count > 0 && (request.Automation.Enabled || Latest is { Allowed: false }) &&
            !await ConfirmAsync("Save and allow", "Saving approves this definition. When enabled its triggers can run the task automatically. Review its instructions, permissions and triggers first.")) return;
        await CheckCurrentAsync();
        await ChangedAsync(await _service.SaveAsync(request, _closed.Token));
        Notice.Text = "Automation saved.";
    });

    private void RunClick(object? sender, RoutedEventArgs e) => _ = ActAsync(async () =>
    {
        if (_current is not { } item) return;
        if (Latest is { Allowed: false } && !await ConfirmAsync("Run once", $"Run “{item.Name}” once without allowing its automatic triggers?")) return;
        await CheckCurrentAsync();
        var response = await _service.RunAsync(new(_epoch, item.Id), _closed.Token);
        Check(response.Status);
        await ShowRunAsync(response.Run);
    });

    private async Task ShowRunAsync(AutomationRunItem? run)
    {
        ShowList(await _service.ListAsync(new(_epoch), _closed.Token));
        Pages.SelectedIndex = 3;
        Notice.Text = run?.Message ?? $"Run {run?.Status}.";
    }

    private Task<bool> ConfirmAsync(string action, string message)
        => LibraryWindow.AskAsync(this, action, new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, action);

    private void TeamClick(object? sender, RoutedEventArgs e) => _ = ActAsync(async () =>
    {
        var response = await _service.TeamAutomationsAsync(new(_epoch), _closed.Token);
        Check(response.Status);
        if (response.Items.Length == 0)
        {
            Notice.Text = "No shared automations are available to edit.";
            return;
        }
        var picker = new ComboBox
        {
            ItemsSource = response.Items.Select(i => new Choice(i.Id, $"{i.Name} · {i.ScopeName} · {i.MachineName}")).ToList(),
            SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        if (!await LibraryWindow.AskAsync(this, "Open a shared automation here", picker, "Open for editing") || picker.SelectedIndex < 0) return;
        var item = response.Items[picker.SelectedIndex];
        await ChangedAsync(await _service.OpenTeamAutomationAsync(new(_epoch, item.LinkId, item.Id, item.MachineId), _closed.Token));
    });

    private void PlacementClick(object? sender, RoutedEventArgs e) => _ = ActAsync(async () =>
    {
        if (Value(Machine) is { } machine)
        {
            var response = await _service.PublishTargetsAsync(new(_epoch, machine), _closed.Token);
            Check(response.Status);
            PlacementInfo.Text = response.Targets.Length == 0 ? "No publishing scopes found for this device."
                : string.Join("\n", response.Targets.Select(t => $"{t.Name} · {t.Scope}"));
            return;
        }
        var pool = await _service.PoolMachinesAsync(new(_epoch, Values(Tags), Value(Publish)), _closed.Token);
        Check(pool.Status, pool.Problem);
        PlacementInfo.Text = pool.Problem ?? (pool.Members.Count > 0
            ? string.Join("\n", pool.Members.Select(m => $"{m.Name} · {(m.Online ? "online" : "offline")} · {m.Id}"))
            : pool.Tags.Count > 0 ? $"Available tags · {string.Join(", ", pool.Tags)}" : "No machines found in the linked servers.");
    });

    private void TryClick(object? sender, RoutedEventArgs e) => _ = ActAsync(async () =>
    {
        if (_current is not { } item) return;
        if (!await ConfirmAsync("Try task", "Start a real run without posting its answer back? Tools allowed by the autonomy policy are recorded instead of called.")) return;
        await CheckCurrentAsync();
        var response = await _service.TryRunAsync(new(_epoch, item.Id, -1, null), _closed.Token);
        Check(response.Status, response.Message);
        await ShowRunAsync(response.Run);
    });

    private void ShowActivity()
    {
        if (_snapshot is not { } data) return;
        var item = Latest;
        Summary.Text = item is null ? "Choose an action and add optional triggers." : $"{Status(item)} · {item.ProjectName ?? "Chat"}";
        Problem.Text = string.Join("\n", new[] { item?.Problem, item?.WatchProblem, item?.Placement?.Message }
            .Concat(data.Faults.Select(f => $"{f.File} · {f.Message}")).Where(m => !string.IsNullOrEmpty(m)));
        Issues.IsVisible = !string.IsNullOrEmpty(Problem.Text);
        var upcoming = data.Upcoming.Where(d => item is null || item.Id == d.AutomationId)
            .Select(d => $"{data.Items.FirstOrDefault(i => i.Id == d.AutomationId)?.Name} · {d.At.ToLocalTime():ddd HH:mm}").ToList();
        Upcoming.Text = upcoming.Count == 0 ? "No scheduled runs" : string.Join("    ", upcoming);
        History.Children.Clear();
        var runs = _service.Runs(new(_epoch, item?.Id, 50));
        if (runs.Runs.Count == 0) History.Children.Add(new TextBlock { Text = "No runs yet." });
        foreach (var run in runs.Runs)
        {
            var body = new StackPanel { Spacing = 5 };
            body.Children.Add(new TextBlock { Text = $"{run.StartedAt.ToLocalTime():MMM d, HH:mm}  ·  {run.Status}  ·  {run.Trigger}", FontWeight = FontWeight.SemiBold });
            var details = new[] { item is null ? run.Name : null, run.Detail, run.Message, run.Reply, run.Output }.Concat(run.Calls ?? []);
            foreach (var detail in details.Where(d => !string.IsNullOrWhiteSpace(d)))
                body.Children.Add(new SelectableTextBlock { Text = detail, TextWrapping = TextWrapping.Wrap });
            if (run.MachineId is null && run.SessionId is { } id)
            {
                var open = new Button { Content = "Open session" };
                open.Click += (_, _) => Close(id);
                body.Children.Add(open);
            }
            if (run.Status == "running" && item?.Autonomy is not null)
            {
                var take = new Button { Content = "Take over" };
                take.Click += (_, _) => _ = ActAsync(async () =>
                {
                    var response = await _service.TakeOverAsync(new(_epoch, run.AutomationId, run.Id), _closed.Token);
                    Check(response.Status, response.Message);
                    Notice.Text = response.Message ?? "You now handle approvals for this run.";
                });
                body.Children.Add(take);
            }
            History.Children.Add(new Border { Classes = { "panel" }, Padding = new Thickness(12), Child = body });
        }
    }
}
