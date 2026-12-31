using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Desktop.Native;

internal sealed partial class WorkspacePane
{
    // A draft does not create a durable session or claim a provider until the first send.
    private sealed class SessionTab(NativeProject? project, NativeSession? session)
    {
        internal string? SpaceId { get; init; }
        internal NativeProject? Project { get; set; } = project;
        internal NativeSession? Session { get; set; } = session;
        internal NativeProject? ScopedProject => Project?.ForTab(Session, SpaceId);
        internal string? ScopedSpaceId => ScopedProject?.SpaceId ?? (Session?.Spaces is [var recorded] ? recorded : SpaceId);
        internal string? ProviderKey { get; set; } = session?.ProviderKey;
        internal string? Model { get; set; } = session?.Model;
        internal OwnedSessionSelection? Prepared { get; set; }
        internal string Prompt { get; set; } = "";
        internal List<string> Files { get; } = [];
        internal Queue<(string Text, string[] Files)> Failed { get; } = new();
        internal NativeConversation? Conversation { get; set; }
        internal CancellationTokenSource? Watch { get; set; }
        internal int HistoryLimit { get; set; } = 100;
        internal bool Sending { get; set; }
        internal bool Archiving { get; set; }
        internal string? AnswerDraft { get; set; }
        internal bool HasDraft => Failed.Count != 0 || !string.IsNullOrWhiteSpace(Prompt) || Files.Count != 0;
        internal int PendingReceipts { get; set; }
        internal bool HasActiveWork => Sending || Archiving || PendingReceipts != 0 || Conversation is { Busy: true } or { Request: not null };
        internal bool NeedsConfirmation => HasDraft || HasActiveWork;
        internal TextBlock? Caption { get; set; }

        internal void UpdateCaption()
        {
            if (Caption is null || Session is null) return;
            var state = Conversation switch { { Request: not null } => "Review · ", { Busy: true } => "●  ", _ => "" };
            Caption.Text = state + Session.Title;
        }

        internal void Cancel()
        {
            Watch?.Cancel();
            Watch = null;
        }
    }

    private void SavePrompt()
    {
        if (_current is not { } tab) return;
        tab.AnswerDraft = _request is { AllowText: true } ? Answer.Text : null;
        tab.Prompt = Prompt.Text ?? "";
        tab.Model = Model.Text?.Trim();
    }

    private void SetProvider(SessionTab tab)
    {
        _changing = true;
        try
        {
            var (providers, defaultKey) = tab.Session is null
                ? _sessions.ForDraft(_workspace, tab.Project, tab.SpaceId)
                : (_workspace.Providers, _workspace.DefaultProviderKey);
            var key = tab.ProviderKey ?? defaultKey;
            var chosen = providers.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));
            if (chosen is null && tab.Session is null) chosen = providers.FirstOrDefault();
            Provider.ItemsSource = providers;
            Provider.SelectedItem = chosen;
            if (chosen is null && tab.Session is not null) Provider.PlaceholderText = tab.Session.ProviderKey;
            tab.ProviderKey = chosen?.Key ?? tab.Session?.ProviderKey;
            Model.ItemsSource = chosen?.Models;
            Model.PlaceholderText = chosen?.DefaultModel ?? "Default model";
            Model.Text = tab.Model;
        }
        finally { _changing = false; }
        if (Provider.SelectedItem is NativeProvider provider) _ = LoadModelsAsync(provider);
        UpdateComposer(tab);
    }

    private void ProviderChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_changing || _current is not { Session: null } tab || Provider.SelectedItem is not NativeProvider provider) return;
        tab.ProviderKey = provider.Key;
        Model.ItemsSource = provider.Models;
        Model.PlaceholderText = provider.DefaultModel ?? "Default model";
        Model.Text = tab.Model = null;
        _ = LoadModelsAsync(provider);
        UpdateComposer(tab);
    }

    private async Task LoadModelsAsync(NativeProvider provider)
    {
        try
        {
            var names = await _sessions.ModelsAsync(provider.Key, _lifetime.Token);
            if (!_lifetime.IsCancellationRequested && ReferenceEquals(Provider.SelectedItem, provider)) Model.ItemsSource = names;
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            // A provider can accept an explicit model ID even when discovery is unavailable.
            if (ReferenceEquals(Provider.SelectedItem, provider)) Model.PlaceholderText = "Enter model or use default";
        }
    }

    private void PromptChanged(object? sender, TextChangedEventArgs e)
    {
        if (_current is not { } tab) return;
        tab.Prompt = Prompt.Text ?? "";
        UpdateComposer(tab);
    }

    private void UpdateComposer(SessionTab tab)
    {
        var busy = tab.Conversation?.Busy == true;
        var available = Provider.SelectedItem is NativeProvider;
        var queued = tab.Conversation?.QueuedCount ?? 0;
        var project = tab.Project?.Name;
        WelcomeTitle.Text = project is null ? "Start a chat" : $"New session in {project}";
        WelcomeText.Text = project is null ? "Ask a question here, or open a project folder to work with its files." : tab.Project!.Folder;
        Prompt.PlaceholderText = project is null ? "Ask CodeAlta a question…" : "Ask CodeAlta to work on this project…";
        Provider.IsEnabled = tab.Session is null && !tab.Sending;
        Model.IsEnabled = !tab.Sending && !busy && available;
        Composer.IsEnabled = !tab.Archiving;
        SessionMenu.IsEnabled = !tab.Archiving;
        Prompt.IsReadOnly = tab.Sending;
        AttachButton.IsEnabled = !tab.Sending;
        Send.IsEnabled = !tab.Archiving && !tab.Sending && available && (tab.Files.Count > 0 || !string.IsNullOrWhiteSpace(Prompt.Text));
        Restore.IsVisible = tab.Failed.Count != 0;
        Restore.IsEnabled = !tab.Sending;
        Stop.IsVisible = busy;
        Send.Content = busy ? "Queue" : "Send";
        Status.Text = tab.Sending ? "Sending…" : tab.Conversation?.Request is not null ? "Waiting for your input" :
            busy ? queued > 0 ? $"Working · {queued} queued" : "Working…" :
            !available ? "Open Providers to configure an account for this session." :
            tab.Prepared is { } pending ? $"Next prompt · {pending.AgentPromptId} · {pending.ReasoningEffort?.ToString() ?? "Default effort"}" :
            tab.Session?.WorkingDirectory is { } path ? $"Ready · {path}" : "Ready";
        StatusDot.Fill = Brush.Parse(!available ? "#E8BE72" : busy ? "#90ADFF" : "#78D9B6");
    }

    private void Attach(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        if (_current is not { Sending: false, Archiving: false } tab) return;
        var files = await _window.StorageProvider.OpenFilePickerAsync(new() { Title = "Attach files", AllowMultiple = true });
        foreach (var item in files)
        {
            if (item.TryGetLocalPath() is { } path && !tab.Files.Contains(path)) tab.Files.Add(path);
        }
        if (_current == tab) RenderAttachments(tab);
    });

    private void RenderAttachments(SessionTab tab)
    {
        Attachments.Children.Clear();
        AttachmentStrip.IsVisible = tab.Files.Count > 0;
        UpdateComposer(tab);
        foreach (var path in tab.Files)
        {
            var remove = new Button { Content = $"{Path.GetFileName(path)}   ×" };
            ToolTip.SetTip(remove, $"Remove {path}");
            remove.Click += (_, _) =>
            {
                if (tab.Sending) return;
                tab.Files.Remove(path);
                RenderAttachments(tab);
            };
            Attachments.Children.Add(remove);
        }
    }

    private void SendClick(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        if (_current is not { Sending: false, Archiving: false } tab || !Send.IsEnabled || tab.ProviderKey is not { } key) return;
        SavePrompt();
        ErrorBanner.IsVisible = false;
        tab.Sending = true;
        UpdateComposer(tab);
        try
        {
            var token = _lifetime.Token;
            if (tab.Session is null)
            {
                tab.Session = await _sessions.CreateAsync(tab.Project?.Id, key, token, tab.SpaceId);
                if (!_tabs.Contains(tab)) return;
                RebuildTabs();
                Watch(tab);
                if (_current == tab) SessionMenu.IsVisible = true;
                tab.UpdateCaption();
            }
            var text = tab.Prompt;
            var files = tab.Files.ToArray();
            var receipt = await _sessions.SendAsync(tab.Session.Id, text, string.IsNullOrWhiteSpace(tab.Model) ? null : tab.Model, token, files, tab.Prepared);
            tab.Prepared = null;
            tab.Prompt = "";
            tab.Files.Clear();
            if (receipt is not null)
            {
                // Keep the tab with its receipt even before the first busy notification arrives.
                tab.PendingReceipts++;
                _ = RunAsync(async () =>
                {
                    try
                    {
                        var result = await receipt.Completion.WaitAsync(token);
                        if (result.Outcome != OwnedSessionCommandOutcome.Failed || !_tabs.Contains(tab)) return;
                        tab.Failed.Enqueue((text, files));
                        if (_current == tab) UpdateComposer(tab);
                    }
                    finally { tab.PendingReceipts--; }
                });
            }
            if (_current == tab)
            {
                Prompt.Text = "";
                RenderAttachments(tab);
                Prompt.Focus();
            }
            await ReloadAsync();
        }
        finally
        {
            tab.Sending = false;
            if (_current == tab) UpdateComposer(tab);
        }
    });

    private void RestoreClick(object? sender, RoutedEventArgs e)
    {
        if (_current is not { Sending: false, Archiving: false } tab || !tab.Failed.TryDequeue(out var failed)) return;
        SavePrompt();
        if (failed.Text.Length > 0) Prompt.Text = tab.Prompt.Length == 0 ? failed.Text : tab.Prompt + "\n" + failed.Text;
        foreach (var path in failed.Files)
            if (!tab.Files.Contains(path)) tab.Files.Add(path);
        RenderAttachments(tab);
        Prompt.Focus();
    }

    private void StopClick(object? sender, RoutedEventArgs e)
    {
        if (_current?.Session is { } session) _ = RunAsync(() => _sessions.AbortAsync(session.Id, _lifetime.Token));
    }

    private void ProvidersClick(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        var pane = _window.Active;
        pane.SavePrompt();
        await new ProviderWindow(_config, _login, _epoch).ShowDialog(_window);
        await ReloadAsync();
        if (pane._current is { } tab) pane.SetProvider(tab);
    });
}
