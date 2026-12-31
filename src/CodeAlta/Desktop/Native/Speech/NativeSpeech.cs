using Avalonia.Controls;
using CodeAlta.Catalog;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Desktop.Speech;

namespace CodeAlta.Desktop.Native;

/// <summary>One speech worker and at most one microphone across all desktop windows.</summary>
internal sealed class NativeSpeech : IAsyncDisposable
{
    internal SherpaRuntime? Runtime { get; }
    private readonly SemaphoreSlim _recording = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private SpeechWindow? _dialog;

    internal NativeSpeech(CatalogOptions catalog, string epoch, bool isolated)
    {
        Epoch = epoch;
        if (isolated)
        {
            Service = new();
            return;
        }
        Runtime = new(catalog.RuntimeRoot, catalog.SpeechRoot,
            SpeechModelCatalog.FindEngine(SpeechModelCatalog.CurrentRuntimeIdentifier()), handler: null);
        Service = new(catalog, epoch, Runtime);
    }

    internal NativeSpeech(SpeechService service, string epoch, INativeMicrophone microphone)
    {
        Service = service;
        Epoch = epoch;
        Microphone = microphone;
    }

    internal SpeechService Service { get; }
    internal string Epoch { get; }
    private INativeMicrophone Microphone { get; } = new NativeMicrophone();

    internal async Task<string?> ShowAsync(Window owner)
    {
        if (_dialog is not null)
        {
            _dialog.Activate();
            return null;
        }
        _dialog = new(this);
        try { return await _dialog.ShowDialog<string?>(owner); }
        finally { _dialog = null; }
    }

    // Stop finalizes the current utterance. Cancel, closing the window or withdrawing permission discards it.
    internal Task<string> RecordAsync(IProgress<SpeechTranscript> progress, CancellationToken stop, CancellationToken cancel)
        => Task.Run(async () =>
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token, cancel);
            if (!_recording.Wait(0, lifetime.Token)) throw new InvalidOperationException("Another dictation is already running.");
            try { return await CaptureAsync(progress, stop, lifetime.Token).ConfigureAwait(false); }
            finally { _recording.Release(); }
        }, cancel);

    private async Task<string> CaptureAsync(IProgress<SpeechTranscript> progress, CancellationToken stop, CancellationToken cancel)
    {
        if (!Service.IsMicrophoneAllowed()) throw new InvalidOperationException("Enable dictation before recording.");
        if (Service.Installer?.IsEngineInstalled != true)
            throw new InvalidOperationException("Install the speech engine and model before recording.");
        var start = await Service.StartAsync(new(Epoch), cancel).ConfigureAwait(false);
        if (start.Id is not { } id) throw new InvalidOperationException($"Could not start dictation ({start.Status}).");

        using var recording = CancellationTokenSource.CreateLinkedTokenSource(cancel, stop);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transcript = ListenAsync();
        var permission = CheckPermissionAsync();
        var finish = false;
        SpeechStopResponse result;
        try
        {
            await ready.Task.WaitAsync(recording.Token).ConfigureAwait(false);
            if (!Service.IsMicrophoneAllowed()) throw new InvalidOperationException("Microphone access was disabled.");
            recording.Token.ThrowIfCancellationRequested();
            var sequence = 0;
            Microphone.Record(bytes =>
            {
                recording.Token.ThrowIfCancellationRequested();
                if (Service.Append(new(Epoch, id, sequence++, Convert.ToBase64String(bytes))).Status != "ok")
                    throw new InvalidOperationException("The speech worker stopped accepting audio.");
            }, recording.Token);
            finish = stop.IsCancellationRequested;
        }
        catch (OperationCanceledException) when (recording.IsCancellationRequested)
        {
            finish = stop.IsCancellationRequested;
        }
        finally
        {
            recording.Cancel();
            try
            {
                // At shutdown CloseAsync terminates the worker. Do not hold up the desktop waiting for its final transcription.
                result = await Service.StopAsync(new(Epoch, id, !finish || cancel.IsCancellationRequested), _shutdown.Token).ConfigureAwait(false);
            }
            finally { await Task.WhenAll(transcript, permission).ConfigureAwait(false); }
        }
        cancel.ThrowIfCancellationRequested();
        if (result.Status != "ok") throw new InvalidOperationException($"Dictation failed ({result.Error ?? result.Status}).");
        return result.Text.Trim();

        async Task ListenAsync()
        {
            try
            {
                await foreach (var update in Service.ListenAsync(new(Epoch, id), recording.Token).ConfigureAwait(false))
                {
                    progress.Report(update);
                    if (update.State == "listening") ready.TrySetResult();
                }
            }
            catch (OperationCanceledException) when (recording.IsCancellationRequested) { }
            finally { recording.Cancel(); }
        }

        async Task CheckPermissionAsync()
        {
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
                while (await timer.WaitForNextTickAsync(recording.Token).ConfigureAwait(false))
                    if (!Service.IsMicrophoneAllowed()) throw new InvalidOperationException("Microphone access was disabled.");
            }
            catch (OperationCanceledException) when (recording.IsCancellationRequested) { }
            finally { recording.Cancel(); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _shutdown.Cancel();
        await _recording.WaitAsync().ConfigureAwait(false);
        try { await Service.CloseAsync().ConfigureAwait(false); }
        finally
        {
            if (Runtime is not null) await Runtime.CloseAsync().ConfigureAwait(false);
            _shutdown.Dispose();
            _recording.Dispose();
        }
    }
}
