using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Native;

internal sealed partial class SpeechWindow : Window
{
    private readonly NativeSpeech _speech;
    private readonly CancellationTokenSource _closed = new();
    private SpeechListingResponse? _listing;
    private CancellationTokenSource? _stop, _cancel;
    private bool _changing, _saving, _downloading;

    internal SpeechWindow(NativeSpeech speech)
    {
        _speech = speech;
        InitializeComponent();
        Opened += (_, _) => _ = LoadAsync();
        Closed += (_, _) => _closed.Cancel();
    }

    private SpeechService Service => _speech.Service;
    private string Epoch => _speech.Epoch;
    private SpeechModelInfo? Selected => (Models.SelectedItem as Choice)?.Model;
    private string ModelValue => Selected?.Value ?? CustomAddress.Text?.Trim() ?? "";

    private sealed record Choice(SpeechModelInfo? Model)
    {
        public override string ToString() => Model is null ? "Custom Hugging Face repository…" :
            Model.Installed ? $"{Model.Name}  ·  Installed" : Model.Name;
    }

    private async Task LoadAsync()
    {
        try
        {
            ShowListing(await Service.ReadAsync(new(Epoch), _closed.Token));
            if (_listing?.Supported != true) return;
            await foreach (var state in Service.WatchAsync(new(Epoch), _closed.Token))
            {
                if (_closed.IsCancellationRequested) return;
                _downloading = state.State is "downloading" or "installing";
                Download.IsVisible = _downloading;
                if (_downloading)
                {
                    var bytes = state.TotalBytes > 0 ? $" · {Size(state.ReceivedBytes)} of {Size(state.TotalBytes)}" : "";
                    var action = state.State == "installing" ? "Installing" : "Downloading";
                    DownloadState.Text = $"{action} {state.ModelName ?? "model"}{bytes}";
                    DownloadProgress.IsIndeterminate = state.TotalBytes <= 0;
                    if (state.TotalBytes > 0) DownloadProgress.Value = (double)state.ReceivedBytes / state.TotalBytes;
                }
                else if (state.State != "idle")
                {
                    ShowListing(await Service.ReadAsync(new(Epoch), _closed.Token));
                    if (state.State == "failed") Notice.Text = $"Installation failed ({state.Error}).";
                    if (state.State == "canceled") Notice.Text = "Download canceled. Download again to resume.";
                }
                UpdateButtons();
            }
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private void ShowListing(SpeechListingResponse listing)
    {
        if (_closed.IsCancellationRequested) return;
        if (listing.Status != "ok")
        {
            Notice.Text = listing.Error ?? (listing.Status == "unavailable"
                ? "Dictation is unavailable in this isolated workspace." : $"Cannot access speech settings ({listing.Status}).");
            return;
        }
        _changing = true;
        _listing = listing;
        Allow.IsChecked = listing.Enabled;
        var choices = listing.Models.Select(model => new Choice(model)).Append(new(null)).ToArray();
        Models.ItemsSource = choices;
        Models.SelectedItem = choices.FirstOrDefault(choice => choice.Model?.Id == listing.ModelId) ?? choices[0];
        _changing = false;
        UpdateButtons();
        Notice.Text = !listing.Supported ? "The local speech engine does not support this platform." :
            !listing.Enabled ? "Enable dictation and apply the settings to use your microphone." :
            Ready ? "Start recording to use your default microphone. Nothing is sent automatically." :
            "Download the selected model and speech engine to record.";
    }

    private bool Ready => Selected?.Installed == true && Service.Installer?.IsEngineInstalled == true;

    private void UpdateButtons()
    {
        if (_listing is null || _changing || _closed.IsCancellationRequested) return;
        var dirty = Allow.IsChecked != _listing.Enabled || ModelValue != _listing.Model;
        var recording = _stop is not null;
        Options.IsEnabled = _listing.Supported && !_downloading && !_saving && !recording;
        ApplySettings.IsEnabled = dirty && ModelValue.Length > 0;
        CustomAddress.IsVisible = Selected is null;
        ModelDetail.Text = Selected is { } model
            ? string.Join("  ·  ", new[] { model.Author, model.Languages, model.License, Size(model.Bytes) }.Where(s => s.Length > 0))
            : "Enter a compatible repository URL and apply the settings before downloading.";
        InstallModel.Content = Selected?.Installed == true ? "Download engine" : "Download model";
        InstallModel.IsVisible = !Ready;
        InstallModel.IsEnabled = !dirty && Selected is not null;
        RemoveModel.IsVisible = Selected?.Installed == true;
        Record.Content = recording ? "Stop recording" : "Start recording";
        Record.IsEnabled = recording ? !_stop!.IsCancellationRequested && _cancel?.IsCancellationRequested != true :
            Options.IsEnabled && !dirty && _listing.Enabled && Ready;
        Discard.IsVisible = recording;
        Discard.IsEnabled = _cancel?.IsCancellationRequested != true;
        Transcript.IsReadOnly = recording;
        Insert.IsEnabled = !recording && !string.IsNullOrWhiteSpace(Transcript.Text);
    }

    private static string Size(long bytes) => bytes <= 0 ? "Size unknown" : $"{bytes / 1048576d:N1} MiB";
    private void ModelChanged(object? sender, SelectionChangedEventArgs e) => SettingChanged(sender, e);
    private void SettingChanged(object? sender, RoutedEventArgs e)
    {
        if (_changing || _listing is null) return;
        UpdateButtons();
        if (ApplySettings.IsEnabled) Notice.Text = "Apply your changes before recording or downloading.";
    }

    private void TranscriptChanged(object? sender, TextChangedEventArgs e)
    {
        if (Insert is not null) Insert.IsEnabled = _stop is null && !string.IsNullOrWhiteSpace(Transcript.Text);
    }

    private void SaveClick(object? sender, RoutedEventArgs e) => _ = ChangeAsync(async token =>
        ShowListing(await Service.SaveSettingsAsync(new(Epoch, Allow.IsChecked == true, ModelValue), token)));

    private void InstallClick(object? sender, RoutedEventArgs e) => _ = ChangeAsync(async token =>
    {
        if (Selected is not { } model) return;
        var source = model.Preset ? model.Name : model.Value;
        var details = model.Installed ? "the missing speech engine" : $"{source} ({Size(model.Bytes)}) and any required speech engine files";
        if (!await ConfirmAsync($"Download {details} for local transcription? Downloads continue if this window closes.", "Download")) return;
        var result = await Service.InstallAsync(new(Epoch, model.Value), token);
        if (result.Status != "ok") Notice.Text = $"Cannot download this model ({result.Status}).";
    });

    private void CancelDownloadClick(object? sender, RoutedEventArgs e) => Service.CancelInstall(new(Epoch));

    private void DeleteClick(object? sender, RoutedEventArgs e) => _ = ChangeAsync(async token =>
    {
        if (Selected is not { Installed: true } model || !await ConfirmAsync(
            $"Remove {model.Name} ({Size(model.Bytes)}) from the local cache? You can download it again later.", "Remove")) return;
        ShowListing(await Service.DeleteAsync(new(Epoch, model.Id), token));
    });

    private Task<bool> ConfirmAsync(string question, string action) =>
        LibraryWindow.AskAsync(this, "Speech models", new TextBlock { Text = question, TextWrapping = TextWrapping.Wrap }, action);

    private async Task ChangeAsync(Func<CancellationToken, Task> action)
    {
        if (_saving || _stop is not null || _downloading) return;
        _saving = true;
        UpdateButtons();
        try { await action(_closed.Token); }
        catch (Exception ex) { ShowError(ex); }
        finally
        {
            _saving = false;
            UpdateButtons();
        }
    }

    private void ShowError(Exception ex)
    {
        if (!_closed.IsCancellationRequested)
            Notice.Text = ex is IOException or InvalidOperationException or PlatformNotSupportedException ? ex.Message : "Could not complete the speech operation.";
    }

    private void RecordClick(object? sender, RoutedEventArgs e)
    {
        if (!Record.IsEnabled) return;
        if (_stop is null) _ = RecordAsync();
        else
        {
            _stop.Cancel();
            Microphone.Text = "Finishing transcript…";
            UpdateButtons();
        }
    }

    private void DiscardClick(object? sender, RoutedEventArgs e)
    {
        _cancel?.Cancel();
        Microphone.Text = "Stopping…";
        UpdateButtons();
    }

    private async Task RecordAsync()
    {
        using var stop = _stop = new CancellationTokenSource();
        using var cancel = _cancel = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
        var original = Transcript.Text ?? "";
        var prefix = string.IsNullOrWhiteSpace(original) ? "" : original.TrimEnd() + " ";
        UpdateButtons();
        Microphone.Text = "Loading speech model…";
        Notice.Text = "Stop to review the transcript, or discard this recording.";
        var progress = new Progress<SpeechTranscript>(update =>
        {
            if (_stop != stop || stop.IsCancellationRequested || cancel.IsCancellationRequested || update.State != "listening") return;
            Microphone.Text = "●  Recording";
            Transcript.Text = prefix + $"{update.FinalText} {update.PartialText}".Trim();
            Transcript.CaretIndex = Transcript.Text.Length;
        });
        try
        {
            var text = await _speech.RecordAsync(progress, stop.Token, cancel.Token);
            cancel.Token.ThrowIfCancellationRequested();
            Transcript.Text = text.Length == 0 ? original : prefix + text;
            Notice.Text = text.Length == 0 ? "No speech detected. Check your microphone and try again." : "Review or edit the transcript before inserting.";
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            Transcript.Text = original;
            Notice.Text = "Recording discarded.";
        }
        catch (Exception ex)
        {
            Transcript.Text = original;
            ShowError(ex);
        }
        finally
        {
            _stop = _cancel = null;
            Microphone.Text = "Microphone off";
            UpdateButtons();
        }
    }

    private void CloseClick(object? sender, RoutedEventArgs e) => Close();
    private void InsertClick(object? sender, RoutedEventArgs e)
    {
        if (_stop is null && !string.IsNullOrWhiteSpace(Transcript.Text)) Close(Transcript.Text.Trim());
    }
}
