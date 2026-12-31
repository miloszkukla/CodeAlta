using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using CodeAlta.Agent;
using CodeAlta.Catalog;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Orchestration.Hosting;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Desktop.Native;

internal sealed partial class SessionActionsWindow : Window
{
    private sealed record Choice(string? Key, string Name)
    {
        public override string ToString() => Name;
    }

    private readonly CodeAltaHost _host;
    private readonly SessionUsageService _usage;
    private readonly string _epoch;
    private readonly SessionViewDescriptor _session;
    private readonly Action<string> _restore;
    private readonly CancellationTokenSource _closed = new();
    private readonly OwnedSessionSelection? _prepared;
    private readonly string? _model;
    private OwnedSelectionChoices? _choices;
    private SessionRuntimeCurrentState? _state;
    private (string Id, string Text)? _steer;
    private bool _busy;
    internal bool ResetSelection { get; private set; }
    internal bool Compacted { get; private set; }

    internal SessionActionsWindow(CodeAltaHost host, string epoch, SessionViewDescriptor session,
        OwnedSessionSelection? prepared, string? model, Action<string> restore)
    {
        (_host, _epoch, _session, _prepared, _model, _restore) = (host, epoch, session, prepared, model, restore);
        _usage = new(host.RuntimeService, host.WorkspaceReads, epoch);
        InitializeComponent();
        SessionTitle.Text = session.Title;
        Reset.IsVisible = prepared is not null;
        Opened += (_, _) => _ = RunAsync(LoadAsync);
        Closed += (_, _) => _closed.Cancel();
    }

    private string Id => _session.SessionId;
    private CancellationToken Token => _closed.Token;

    private async Task RunAsync(Func<Task> action)
    {
        if (_busy) return;
        _busy = true;
        Pages.IsEnabled = Refresh.IsEnabled = false;
        Notice.Text = "Working…";
        try
        {
            await action();
            if (Notice.Text == "Working…") Notice.Text = "";
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Notice.Text = ex is InvalidOperationException or ArgumentException ? ex.Message : "Could not complete the request. Refresh to check the session.";
        }
        finally
        {
            _busy = false;
            Pages.IsEnabled = Refresh.IsEnabled = true;
        }
    }

    private async Task LoadAsync()
    {
        await LoadStateAsync();
        var project = _session.ProjectRef;
        var response = await _usage.ReadAsync(new(_epoch, Id, project is null ? "global" : "project", project,
            project is null ? null : _session.WorkingDirectory, true, _session.CreatedAt.ToString("O", CultureInfo.InvariantCulture)), Token);
        Usage.Text = SessionUsageText.Describe(response);
        var window = response.Observation?.Window;
        ContextLabel.Text = window?.CurrentTokens is { } current
            ? $"{current} of {window.TokenLimit ?? "unknown"} tokens" : "No context estimate available";
        Meter.IsVisible = false;
        if (long.TryParse(window?.CurrentTokens, out var used) && long.TryParse(window.TokenLimit, out var limit) && limit > 0)
        {
            Meter.Value = Math.Clamp(used * 100d / limit, 0, 100);
            Meter.IsVisible = true;
        }
        var options = await _host.Commands.GetSessionOptionsAsync(Id, Token);
        var settings = AgentSessionOptions.Of(options.Options);
        Options.IsEnabled = options.Status == "ok";
        AllowChildren.IsChecked = settings.SubSessions;
        PrivateSession.IsChecked = settings.Private;
        FastMode.IsChecked = settings.FastMode;
        _choices = await _host.Commands.GetObservedSelectionChoicesAsync(Id, Token);
        if (_choices is not null && _choices.Models.Count == 0)
        {
            try { _choices = await _host.Commands.GetSelectionChoicesAsync(Id, Token); }
            catch (Exception) when (!Token.IsCancellationRequested) { ChoiceHint.Text = "Couldn't refresh the model list. The session can keep its current model."; }
        }
        Apply.IsEnabled = _choices is not null && _state?.Entry?.ActiveRunId is null && _state?.CoordinatorTransitionInProgress == false;
        if (_choices is not { } choices)
        {
            ChoiceHint.Text = "No prompt choices are available for this session.";
            return;
        }
        var selection = _prepared ?? choices.Current;
        SetChoices(AgentPicker, choices.Prompts.Select(p => new Choice(p.Id, p.Name)), selection.AgentPromptId);
        SetChoices(ModelPicker, choices.Models.Select(m => new Choice(m.Id, m.Name)), _model ?? selection.ModelId, "Keep current model");
        RefreshEfforts();
        SetChoices(PermissionPicker, choices.PermissionModes.Select(mode => new Choice(mode, mode)), _prepared?.PermissionMode,
            $"Keep current · {choices.Current.PermissionMode ?? choices.DefaultPermissionMode ?? "provider default"}");
        PermissionPicker.IsEnabled = choices.PermissionModes.Count != 0;
        var model = choices.Models.FirstOrDefault(m => m.Id == choices.Current.ModelId);
        var sizes = (model?.ContextSizes ?? []).Select(size => new Choice(size.ToString(CultureInfo.InvariantCulture), size.ToString("N0")));
        SetChoices(ContextSizes, sizes, settings.ContextSize?.ToString(CultureInfo.InvariantCulture), "Model default");
        ContextSizes.IsEnabled = ContextSizes.ItemCount > 1;
        ChoiceHint.Text = !Apply.IsEnabled ? "Wait for the current turn to finish to change these settings." :
            choices.Adaptive || choices.Tier is not null ? "A model tier is active. Choosing a specific model may override the tier." : "";
    }

    private static void SetChoices(ComboBox picker, IEnumerable<Choice> choices, string? selected, string? defaultName = null)
    {
        var items = choices.ToList();
        if (defaultName is not null) items.Insert(0, new(null, defaultName));
        if (selected is not null && !items.Any(i => i.Key == selected)) items.Add(new(selected, selected));
        picker.ItemsSource = items;
        picker.SelectedItem = items.FirstOrDefault(i => i.Key == selected) ?? items.FirstOrDefault();
    }

    private static string? Key(ComboBox picker) => (picker.SelectedItem as Choice)?.Key;

    private void ModelChanged(object? sender, SelectionChangedEventArgs e) => RefreshEfforts();

    private void RefreshEfforts()
    {
        if (_choices is not { } choices) return;
        var id = Key(ModelPicker) ?? choices.Current.ModelId;
        var model = choices.Models.FirstOrDefault(m => m.Id == id);
        var selection = _prepared ?? choices.Current;
        var selected = id == selection.ModelId ? selection.ReasoningEffort : model?.StartEffort;
        var efforts = model?.Efforts ?? [];
        SetChoices(EffortPicker, efforts.Select(e => new Choice(e.ToString(), e.ToString())),
            selected.HasValue && efforts.Contains(selected.Value) ? selected.ToString() : null, "Automatic");
        EffortPicker.IsEnabled = efforts.Count > 0;
    }

    private void ApplyClick(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        var effort = Enum.TryParse<AgentReasoningEffort>(Key(EffortPicker), out var value) ? value : (AgentReasoningEffort?)null;
        var check = await _host.Commands.CheckSelectionAsync(Id, Key(ModelPicker), effort, Key(AgentPicker), Key(PermissionPicker), Token);
        if (check.Selection is not { } selection || selection.ProviderKey != _session.ResolvedProviderKey)
            throw new InvalidOperationException($"The choices are no longer available ({check.Status}). Refresh the session.");
        Close(selection);
    });

    private void ResetClick(object? sender, RoutedEventArgs e)
    {
        ResetSelection = true;
        Close();
    }

    private void SaveOptionsClick(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        var result = await _host.Commands.SetSessionOptionsAsync(Id, new AgentSessionOptions
        {
            SubSessions = AllowChildren.IsChecked == true,
            Private = PrivateSession.IsChecked == true,
            FastMode = FastMode.IsChecked,
            ContextSize = long.TryParse(Key(ContextSizes), out var size) ? size : null,
        }, Token);
        Notice.Text = result.Status == "ok" ? "Session options saved." : $"Could not save options ({result.Status}).";
    });

    private void RefreshClick(object? sender, RoutedEventArgs e) => _ = RunAsync(LoadAsync);
    private void CloseClick(object? sender, RoutedEventArgs e) => Close();

    private async Task LoadStateAsync()
    {
        _state = await _host.RuntimeService.GetCurrentStateAsync(Id, Token);
        var entry = _state.Entry;
        var attached = !_state.CoordinatorTransitionInProgress && entry is { IsRetiring: false, IsTerminated: false };
        var running = entry?.ActiveRunId is not null;
        StateLabel.Text = $"{_session.ResolvedProviderKey} · {(running ? "Running" : attached ? "Idle" : "Saved session")}";
        Compact.IsEnabled = attached && !running && entry?.QueueDrainInProgress == false;
        Steering.IsVisible = attached && running;
        QueueItems.Children.Clear();
        var pending = await _host.RuntimeService.GetQueuedPromptsAsync(_session, Token);
        QueuePage.Header = pending.Count == 0 ? "Queue" : $"Queue ({pending.Count})";
        if (pending.Count == 0) QueueItems.Children.Add(new TextBlock { Text = "No pending prompts.", Classes = { "muted" } });
        foreach (var queued in pending)
        {
            var title = $"{queued.Kind} · {queued.State} · {queued.CreatedAt.ToLocalTime():HH:mm}";
            var text = queued.PromptPreview ?? queued.Prompt;
            if (queued.Images is { Count: > 0 }) text += $"\n{queued.Images.Count} attachment(s)";
            var actions = Card(QueueItems, title, text);
            if (queued.State != "queued") continue;
            if (queued.Kind == "queue" && queued.Images is not { Count: > 0 })
                ActionButton(actions, "Move to composer", () => RemoveAsync(queued, true));
            ActionButton(actions, "Remove", () => RemoveAsync(queued, false));
        }
        BackgroundItems.Children.Clear();
        foreach (var background in entry?.BackgroundTasks ?? [])
        {
            var actions = Card(BackgroundItems, $"{background.Kind} · {background.Outcome?.ToString() ?? "Running"}", background.Description ?? background.TaskId);
            if (background.Outcome is null)
                ActionButton(actions, "Stop", async () =>
                {
                    if (!await ConfirmAsync("Stop task", "Stop this background task?")) return;
                    var status = await _host.Commands.StopBackgroundTaskAsync(Id, background.TaskId, Token);
                    Notice.Text = status == "ok" ? "Stop requested." : $"The task is unavailable ({status}).";
                    await LoadStateAsync();
                });
        }
        if (BackgroundItems.Children.Count == 0) BackgroundItems.Children.Add(new TextBlock { Text = "No background tasks.", Classes = { "muted" } });
    }

    private static StackPanel Card(StackPanel target, string title, string text)
    {
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var body = new StackPanel { Spacing = 6, Children =
        {
            new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
            new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, actions,
        }};
        target.Children.Add(new Border { Classes = { "panel" }, Padding = new Thickness(12), Child = body });
        return actions;
    }

    private void ActionButton(StackPanel panel, string title, Func<Task> command)
    {
        var button = new Button { Content = title };
        button.Click += (_, _) => _ = RunAsync(command);
        panel.Children.Add(button);
    }

    private Task<bool> ConfirmAsync(string action, string message)
        => LibraryWindow.AskAsync(this, action, new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, action);

    private async Task RemoveAsync(SessionViewQueuedPrompt queued, bool restore)
    {
        if (!restore && !await ConfirmAsync("Remove prompt", "Remove this queued prompt before it starts?")) return;
        var result = await _host.RuntimeService.RemoveQueuedPromptAsync(_session, queued.QueueItemId, Token);
        if (result == QueuedPromptRemoval.Removed && restore) _restore(queued.Prompt);
        Notice.Text = result switch
        {
            QueuedPromptRemoval.Removed => restore ? "Moved to the composer." : "Prompt removed.",
            QueuedPromptRemoval.Sending => "That prompt is already being sent.",
            _ => "That prompt is no longer queued.",
        };
        await LoadStateAsync();
    }

    private void StopChildrenClick(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        if (!await ConfirmAsync("Stop child sessions", "Stop all child agents of this session and clear their queued prompts?")) return;
        var result = await _host.Commands.StopSubAgentsAsync(Id, cancellationToken: Token);
        Notice.Text = $"Stopped {result.Stopped.Count} child sessions. Removed {result.ClearedQueuedPrompts} waiting prompts.";
        await LoadStateAsync();
    });

    // Both operations target the attachment and run shown to the user. Re-reading them after a
    // confirmation could silently steer a later run or compact a newer attachment.
    private void CompactClick(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        if (_state is not { Entry: { } entry } state || !await ConfirmAsync("Compact context", "Ask the current provider to summarize earlier context?")) return;
        var admission = _host.Commands.AdmitCompact(new(Guid.NewGuid().ToString("D"), Id, state.RuntimeInstanceId, entry.AttachmentGeneration), Token);
        var result = await FinishAsync(admission);
        Compacted = true;
        await LoadAsync();
        Notice.Text = result.Message ?? "Compaction completed.";
    });

    private void SteerClick(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        if (_state is not { Entry: { ActiveRunId: { } run } entry } state || string.IsNullOrWhiteSpace(Instruction.Text))
            throw new InvalidOperationException("Enter guidance for the running turn.");
        var request = new OwnedTextSteerRequest(Guid.NewGuid().ToString("D"), Id, state.RuntimeInstanceId, entry.AttachmentGeneration, run, Instruction.Text)
            { Skills = true };
        var result = await FinishAsync(_host.Commands.AdmitSteer(request, Token));
        Instruction.Text = "";
        if (result.RunId is not null)
        {
            _steer = (request.ClientRequestId, request.Text);
            Withdraw.IsVisible = true;
        }
        Notice.Text = result.Message ?? "Guidance submitted.";
    });

    private void WithdrawClick(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        if (_steer is not { } last) return;
        var status = await _host.Commands.TryWithdrawSteerAsync(Id, last.Id, Token);
        if (status == "withdrawn") Instruction.Text = string.IsNullOrWhiteSpace(Instruction.Text) ? last.Text : Instruction.Text + "\n" + last.Text;
        Notice.Text = status == "withdrawn" ? "Guidance withdrawn." : $"Unable to withdraw guidance ({status}).";
        Withdraw.IsVisible = false;
        _steer = null;
    });

    private async Task<OwnedSessionCommandResult> FinishAsync(OwnedSessionCommandAdmission admission)
    {
        if (admission.Receipt is not { } receipt) throw new InvalidOperationException($"The session declined this request ({admission.Kind}).");
        var result = await receipt.Completion.WaitAsync(Token);
        return result.Outcome == OwnedSessionCommandOutcome.Completed ? result
            : throw new InvalidOperationException(result.Message ?? $"Request failed ({result.Code ?? result.Outcome.ToString()}).");
    }
}
