using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using CodeAlta.Agent;
using CodeAlta.Desktop.Native;
using CodeAlta.LiveTool;
using CodeAlta.Plugin.Statistics;
using CodeAlta.Plugin.Statistics.History;
using CodeAlta.Plugin.Statistics.Query;
using CodeAlta.Plugin.Statistics.Tests;
using CodeAlta.Plugins;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Desktop.Tests;

[TestClass]
[DoNotParallelize]
public sealed class NativeStatisticsTests
{
    [TestMethod]
    public void FiltersAreExplicitAndAnUnboundedDateRangeHasNoPreviousPeriod()
    {
        var request = NativeStatistics.Request("30d", "project-id");
        Assert.AreEqual("project-id", request.Filter.Project);
        Assert.AreEqual(StatisticsComparison.PreviousPeriod, request.Comparison);
        var all = NativeStatistics.Request("all", null);
        Assert.IsTrue(all.Filter.IsEmpty);
        Assert.AreEqual(StatisticsComparison.None, all.Comparison);
        Assert.AreEqual("1 h 30 min", NativeStatistics.Format(5_400_000, "ms"));
        Assert.AreEqual("2 min 1 s", NativeStatistics.Format(121_000, "ms"));
        Assert.IsFalse(NativeStatistics.CanQuery(new() { State = HistoryState.Starting }));
        Assert.IsFalse(NativeStatistics.CanQuery(new() { State = HistoryState.NeedsChoice }));
        Assert.IsTrue(NativeStatistics.CanQuery(new() { State = HistoryState.Paused }));
    }

    [TestMethod]
    public Task DashboardRespectsHistoryChoiceThenUsesTheActivePluginForChartsAndRankings() => NativeUiTest.RunAsync(async () =>
    {
        var root = Directory.CreateTempSubdirectory("alta-native-statistics-");
        using var timeout = new CancellationTokenSource(TestTime.Seconds(35));
        try
        {
            var journals = new Journal();
            var plugin = new StatisticsPlugin(journals, TimeSpan.Zero, TimeSpan.Zero);
            using var ui = new DesktopPluginUi();
            using var broker = new DesktopCanvases(ui);
            ui.Modules = broker.Modules;
            await using var runtime = new PluginRuntimeManager();
            await runtime.StartAsync(new PluginRuntimeManagerOptions
            {
                GlobalRoot = Directory.CreateDirectory(Path.Combine(root.FullName, "home")).FullName,
                StateRoot = Path.Combine(root.FullName, "state"),
                Frontend = PluginFrontends.Desktop,
                IsHeadless = true,
                Services = new DesktopPluginServices(new PluginAltaServiceBridge(), ui, broker),
                BuiltIns = [new BuiltInPluginDefinition
                {
                    Id = "statistics", DisplayName = "Statistics", PluginType = plugin.GetType(), Factory = () => plugin,
                }],
            });
            broker.Attach(runtime, () => "work");
            var service = plugin.Statistics!;
            async Task WaitAsync(Func<bool> done)
            {
                while (!done()) await Task.Delay(20, timeout.Token);
            }
            static void Click(Window window, string name) =>
                window.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == name)
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            await WaitAsync(() => service.Status.State == HistoryState.NeedsChoice);
            var dashboard = new NativeStatistics(service, null);
            dashboard.Show();
            try
            {
                Click(dashboard, "Refresh");
                Click(dashboard, "Choose history…");
                var choice = dashboard.OwnedWindows.OfType<Window>().Single();
                Assert.IsNull(choice.GetVisualDescendants().OfType<ComboBox>().Single().SelectedItem);
                Click(choice, "Cancel");
                await WaitAsync(() => dashboard.GetVisualDescendants().OfType<Button>().Any(b => b.Content as string == "Choose history…" && b.IsEnabled));
                Assert.IsNull(service.Status.Choice);
                Assert.AreEqual(0, journals.OpenCount);

                Click(dashboard, "Choose history…");
                var accepted = dashboard.OwnedWindows.OfType<Window>().Single();
                accepted.GetVisualDescendants().OfType<ComboBox>().Single().SelectedIndex = 1;
                Click(accepted, "Read history");
                await WaitAsync(() => service.Status.State == HistoryState.Done);
                Assert.AreEqual("days:30", service.Status.Choice);
                Assert.IsTrue(journals.OpenCount > 0);
                Click(dashboard, "Refresh");
                bool HasText(string text) => dashboard.GetVisualDescendants().OfType<TextBlock>().Any(label => label.Text == text);
                await WaitAsync(() => HasText("Tokens · 123") && HasText("Rankings"));
                var tile = dashboard.GetVisualDescendants().OfType<Button>().Single(button =>
                    button.Content is StackPanel content && content.Children.OfType<TextBlock>().Any(label => label.Text == "Sessions"));
                tile.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitAsync(() => HasText("Sessions · 1") && HasText("Rankings"));
            }
            finally { dashboard.Close(); }
        }
        finally { root.Delete(recursive: true); }
    });

    private sealed class Journal : ISessionJournalCatalog
    {
        private readonly byte[] _bytes;
        private readonly SessionJournalFile _file;
        private int _opens;
        public int OpenCount => Volatile.Read(ref _opens);

        public Journal()
        {
            var at = DateTimeOffset.UtcNow.AddDays(-1);
            var builder = new JournalBuilder();
            _bytes = builder.Header(at).State(at).User(at.AddSeconds(1), "run", "Synthetic prompt")
                .Usage(at.AddSeconds(5), "run", input: 100, output: 23)
                .Assistant(at.AddSeconds(10), "run").Idle(at.AddSeconds(20), "run", input: 100, output: 23).ToBytes();
            _file = new SessionJournalFile(builder.SessionId, "memory://test", _bytes.Length, at.AddSeconds(20));
        }

        public async IAsyncEnumerable<SessionJournalFile> ListAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return _file;
            await Task.CompletedTask;
        }

        public ValueTask<SessionJournalFile?> GetAsync(string sessionId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(sessionId == _file.SessionId ? _file : null);

        public ValueTask<Stream?> OpenAsync(string sessionId, long offset = 0, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _opens);
            return ValueTask.FromResult<Stream?>(sessionId == _file.SessionId ? new MemoryStream(_bytes, writable: false) { Position = offset } : null);
        }
    }
}
