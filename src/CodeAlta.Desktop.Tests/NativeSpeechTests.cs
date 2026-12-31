using Avalonia.Controls;
using Avalonia.Interactivity;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Speech;
using CodeAlta.Desktop.Native;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Desktop.Speech;
using static CodeAlta.Desktop.Tests.SpeechTestSupport;

namespace CodeAlta.Desktop.Tests;

[TestClass]
[DoNotParallelize]
public sealed class NativeSpeechTests
{
    [TestMethod]
    public Task Record_UsesLocalWorkerAndStopsBeforeInsertingIntoDraft() => NativeUiTest.RunAsync(async () =>
    {
        using var timeout = new CancellationTokenSource(TestTime.Seconds(20));
        await using var fixture = new Fixture();
        fixture.Install();
        var owner = new Window();
        owner.Show();
        var window = new SpeechWindow(fixture.Speech);
        var dialog = window.ShowDialog<string?>(owner);
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        try
        {
            while (!Find<Button>("Record").IsEnabled) await Task.Delay(20, timeout.Token);
            Assert.IsFalse(fixture.Microphone.Opened.Task.IsCompleted, "Viewing speech settings must never open the microphone.");
            Click("Record");
            await fixture.Microphone.Opened.Task.WaitAsync(timeout.Token);
            Assert.IsFalse(Find<Button>("Insert").IsEnabled);
            Click("Record");
            while (!Find<Button>("Insert").IsEnabled) await Task.Delay(20, timeout.Token);
            Assert.IsTrue(fixture.Microphone.Released.Task.IsCompleted);
            Assert.AreEqual("4 windows", Find<TextBox>("Transcript").Text);
            Assert.IsFalse(dialog.IsCompleted, "Stopping must not insert or submit anything.");
            Click("Insert");
            var result = await dialog.WaitAsync(timeout.Token);
            Assert.AreEqual("4 windows", result);
            Assert.AreEqual(("Open 4 windows please", 15), WorkspacePane.InsertTranscript("Open please", 5, result!));
            Assert.AreEqual(0, fixture.Network.Requests.Count);
        }
        finally { owner.Close(); }
    });

    [TestMethod]
    public async Task MissingEngineOrDisabledSpeech_DoesNotOpenMicrophoneOrDownload()
    {
        await using var fixture = new Fixture();
        var speech = fixture.Speech;
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => speech.RecordAsync(new Progress<SpeechTranscript>(), default, default));
        fixture.Install();
        var saved = await speech.Service.SaveSettingsAsync(new(speech.Epoch, false, SpeechSettings.DefaultModel), default);
        Assert.IsFalse(saved.Enabled);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => speech.RecordAsync(new Progress<SpeechTranscript>(), default, default));
        Assert.IsFalse(fixture.Microphone.Opened.Task.IsCompleted);
        Assert.AreEqual(0, fixture.Network.Requests.Count);
        Assert.AreEqual(0, fixture.Workers.Count);
    }

    [TestMethod]
    public async Task RevokingPermission_StopsASilentMicrophoneWithoutWaitingForAnotherAudioFrame()
    {
        using var timeout = new CancellationTokenSource(TestTime.Seconds(20));
        await using var fixture = new Fixture();
        fixture.Install();
        var dictation = fixture.Speech.RecordAsync(new Progress<SpeechTranscript>(), default, timeout.Token);
        await fixture.Microphone.Opened.Task.WaitAsync(timeout.Token);
        fixture.DisableSpeech();
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => dictation.WaitAsync(timeout.Token));
        Assert.IsTrue(fixture.Microphone.Released.Task.IsCompleted);
    }

    [TestMethod]
    public async Task Cancel_DiscardsRecordingAndReleasesDevice()
    {
        using var timeout = new CancellationTokenSource(TestTime.Seconds(20));
        await using var fixture = new Fixture();
        fixture.Install();
        using var cancel = new CancellationTokenSource();
        var dictation = fixture.Speech.RecordAsync(new Progress<SpeechTranscript>(), default, cancel.Token);
        await fixture.Microphone.Opened.Task.WaitAsync(timeout.Token);
        cancel.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => dictation.WaitAsync(timeout.Token));
        Assert.IsTrue(fixture.Microphone.Released.Task.IsCompleted);
        Assert.AreEqual(0, fixture.Network.Requests.Count);
    }

    private sealed class TestMicrophone : INativeMicrophone
    {
        internal TaskCompletionSource Opened { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Record(Action<byte[]> send, CancellationToken token)
        {
            try
            {
                send(Audio(4, loud: true));
                Opened.TrySetResult();
                token.WaitHandle.WaitOne();
            }
            finally { Released.TrySetResult(); }
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private const string Platform = "win-x64";
        private readonly CatalogOptions _options = new() { GlobalRoot = NewRoot() };
        private readonly SherpaRuntime _runtime;
        internal NativeSpeech Speech { get; }
        internal FakeDownloadServer Network { get; } = new();
        internal TestMicrophone Microphone { get; } = new();
        internal List<FakeSpeechWorkerProcess> Workers { get; } = [];

        internal Fixture()
        {
            _runtime = new(_options.RuntimeRoot, _options.SpeechRoot, SpeechModelCatalog.FindEngine(Platform), Network);
            var service = new SpeechService(_options, "host", _runtime, Network, _ =>
            {
                var worker = new FakeSpeechWorkerProcess(new FakeSpeechEngine());
                Workers.Add(worker);
                return worker;
            }, TimeProvider.System);
            Speech = new(service, "host", Microphone);
        }

        internal void Install() => InstallModel(_options.SpeechRoot, Platform, SpeechSettings.DefaultModel, SpeechSettings.DefaultModel);

        internal void DisableSpeech() => new CodeAltaConfigStore(_options).SaveGlobalSpeechSettings(
            new(false, SpeechSettings.DefaultModel, SpeechSettings.ManualSend));

        public async ValueTask DisposeAsync()
        {
            await Speech.DisposeAsync();
            await _runtime.CloseAsync();
            foreach (var worker in Workers) worker.Dispose();
            Network.Dispose();
            if (Directory.Exists(_options.GlobalRoot)) Directory.Delete(_options.GlobalRoot, recursive: true);
        }
    }
}
