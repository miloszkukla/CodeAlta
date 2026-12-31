using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using CodeAlta.Orchestration.Hosting;
using CodeAlta.Plugin.Statistics;
using CodeAlta.Plugin.Statistics.History;
using CodeAlta.Plugin.Statistics.Query;

namespace CodeAlta.Desktop.Native;

/// <summary>Reads the active desktop plugin. The dashboard never opens journals or starts a parallel index.</summary>
internal sealed partial class NativeStatistics : Window
{
    private sealed record Choice<T>(string Label, T Value)
    {
        public override string ToString() => Label;
    }

    private static readonly Choice<string>[] Periods =
    [
        new("Today", "today"), new("Last 7 days", "7d"), new("Last 30 days", "30d"), new("Last 90 days", "90d"),
        new("This year", "year"), new("All indexed dates", "all"),
    ];

    private static readonly Choice<HistoryChoice>[] Choices =
    [
        new("From today", HistoryChoice.FromToday), new("Last 30 days", HistoryChoice.LastDays(30)),
        new("Last 90 days", HistoryChoice.LastDays(90)), new("Last 365 days", HistoryChoice.LastDays(365)),
        new("All history", HistoryChoice.All),
    ];

    private readonly IStatisticsService _service;
    private readonly NativeProject? _project;
    private readonly ComboBox _scope = new() { Width = 202 };
    private readonly ComboBox _period = new() { Width = 156, ItemsSource = Periods, SelectedIndex = 2 };
    private readonly ComboBox _rank = new() { Width = 138, ItemsSource = new[] { "Models", "Tools", "Sessions", "Projects" }, SelectedIndex = 0 };
    private readonly ComboBox _measure = new() { Width = 142, ItemsSource = new[] { "Tokens", "Time", "Calls" }, SelectedIndex = 0 };
    private readonly Grid _rankingHeader;
    private readonly TextBlock _status = Text("", 13);
    private readonly TextBlock _notice = Text("", 12);
    private readonly StackPanel _content = new() { Spacing = 16 };
    private readonly Button _read = new() { Content = "History…" };
    private readonly Button _pause = new();
    private readonly Button _stop = new() { Content = "Stop here" };
    private readonly Button _refresh = new() { Content = "Refresh" };
    private readonly ProgressBar _progress = new() { Height = 4, Maximum = 1 };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private CancellationTokenSource? _query;
    private readonly CancellationTokenSource _lifetime = new();
    private bool _changingHistory;
    private bool _loaded;
    private long _revision = -1;
    private HistoryState? _state;
    private string _metric = "tokens";
    private SummaryResult? _summary;
    private TopResult? _top;

    internal static async Task ShowAsync(Window owner, CodeAltaHost host, NativeProject? project)
    {
        var statistics = host.PluginRuntime.ActivePlugins.Select(p => p.Instance).OfType<StatisticsPlugin>()
            .Select(p => p.Statistics).FirstOrDefault(s => s is not null);
        if (statistics is null) throw new InvalidOperationException("The Statistics plugin is unavailable. Enable it before opening the dashboard.");
        await new NativeStatistics(statistics, project).ShowDialog(owner);
    }

    internal NativeStatistics(IStatisticsService service, NativeProject? project)
    {
        (_service, _project) = (service, project);
        Title = "Statistics";
        Width = 1080;
        Height = 830;
        MinWidth = 860;
        MinHeight = 620;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        _scope.ItemsSource = project is null ? new[] { "All projects" } : new[] { project.Name, "All projects" };
        _scope.SelectedIndex = 0;
        _rankingHeader = Split(Text("Rankings", 18, bold: true), Row(_rank, _measure));
        var title = Text("Statistics", 24, bold: true);
        var filters = Row(_scope, _period, _refresh);
        var heading = Split(title, filters);
        var controls = Row(_read, _pause, _stop);
        var history = Panel(new StackPanel { Spacing = 8, Children = { Split(_status, controls), _progress } });
        var body = new ScrollViewer { Content = _content };
        var layout = new Grid { Margin = new Thickness(22), RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto"), RowSpacing = 14 };
        Add(layout, heading, 0);
        Add(layout, history, 1);
        Add(layout, body, 2);
        Add(layout, _notice, 3);
        Content = layout;

        Opened += (_, _) =>
        {
            _loaded = true;
            _timer.Start();
            Tick(force: true);
        };
        Closed += (_, _) =>
        {
            _loaded = false;
            _timer.Stop();
            _lifetime.Cancel();
            _query?.Cancel();
        };
        _timer.Tick += (_, _) => Tick();
        _refresh.Click += (_, _) => Tick(force: true);
        _scope.SelectionChanged += (_, _) => Tick(force: true);
        _period.SelectionChanged += (_, _) => Tick(force: true);
        var changingMeasure = false;
        _rank.SelectionChanged += (_, _) =>
        {
            changingMeasure = true;
            var index = _measure.SelectedIndex;
            _measure.ItemsSource = new[] { _rank.SelectedIndex == 1 ? "Bytes" : "Tokens", "Time", "Calls" };
            _measure.SelectedIndex = index;
            changingMeasure = false;
            Tick(force: true);
        };
        _measure.SelectionChanged += (_, _) => { if (!changingMeasure) Tick(force: true); };
        _read.Click += (_, _) => _ = ChangeHistoryAsync(PickHistoryAsync);
        _pause.Click += (_, _) => _ = ChangeHistoryAsync(async token =>
        {
            var state = _service.Status.State;
            if (state == HistoryState.Reading) await _service.PauseAsync(token);
            else if (state is HistoryState.Paused or HistoryState.Failed or HistoryState.Done or HistoryState.StoppedHere)
                await _service.ResumeAsync(token);
        });
        _stop.Click += (_, _) => _ = ChangeHistoryAsync(async token =>
        {
            if (await LibraryWindow.AskAsync(this, "Stop reading history?", Text("Statistics already collected will be kept. You can read more history later."), "Stop here"))
                await _service.StopHereAsync(token);
        });
    }

    private void Tick(bool force = false)
    {
        if (!_loaded) return;
        var status = _service.Status;
        _status.Text = Describe(status);
        _progress.IsVisible = status.State is HistoryState.Reading or HistoryState.Paused;
        _progress.IsIndeterminate = status.State == HistoryState.Reading && status.BytesTotal <= 0;
        _progress.Value = status.BytesTotal > 0 ? Math.Clamp((double)status.BytesDone / status.BytesTotal, 0, 1) : 0;
        _read.IsVisible = status.State is HistoryState.NeedsChoice or HistoryState.StoppedHere ||
            (status.State == HistoryState.Done && status.FloorDay is not null);
        _read.Content = status.State == HistoryState.NeedsChoice ? "Choose history…" : "Read more history…";
        _pause.IsVisible = status.State is HistoryState.Reading or HistoryState.Paused or HistoryState.Failed ||
            (status.State is HistoryState.Done or HistoryState.StoppedHere && status.SkippedCount > 0);
        _pause.Content = status.State switch { HistoryState.Reading => "Pause", HistoryState.Paused => "Resume", _ => "Retry" };
        _stop.IsVisible = _progress.IsVisible;
        if (!force && status.State == _state && status.Revision == _revision) return;
        if (!force && _query is not null && status.State == _state) return;
        _state = status.State;
        _revision = status.Revision;
        if (!CanQuery(status))
        {
            _query?.Cancel();
            _content.Children.Clear();
            _content.Children.Add(Panel(Text(status.State == HistoryState.NeedsChoice
                ? "Choose how much session history CodeAlta may read to calculate statistics. The choice applies to every project in this profile. Filtering the dashboard does not expand that choice."
                : status.Error ?? "Waiting for the Statistics plugin…", 15)));
            _notice.Text = "";
            return;
        }
        _ = RefreshAsync(force);
    }

    internal static bool CanQuery(StatisticsStatus state) =>
        state.State is HistoryState.Reading or HistoryState.Paused or HistoryState.Done or HistoryState.StoppedHere;

    internal static string Describe(StatisticsStatus status)
    {
        var description = status.State switch
        {
            HistoryState.NeedsChoice => $"Session history · {status.SessionsTotal:N0} available · Awaiting your choice",
            HistoryState.Failed => "Could not read history",
            HistoryState.Reading => $"Reading history · {status.SessionsDone:N0} of {status.SessionsTotal:N0} sessions",
            HistoryState.Paused => $"History paused · {status.SessionsDone:N0} of {status.SessionsTotal:N0} sessions",
            HistoryState.StoppedHere => "Partial history · Reading stopped",
            HistoryState.Done when status.SkippedCount > 0 => "History read with errors",
            HistoryState.Done => "History up to date",
            _ => "Starting Statistics…",
        };
        if (status.SkippedCount > 0) description += $" · {status.SkippedCount:N0} skipped";
        if (status.PendingFlow > 0) description += $" · {status.PendingFlow:N0} pending";
        return description;
    }

    private async Task PickHistoryAsync(CancellationToken token)
    {
        var options = new ComboBox { ItemsSource = Choices, PlaceholderText = "Choose a range", HorizontalAlignment = HorizontalAlignment.Stretch };
        var content = new StackPanel
        {
            Spacing = 14,
            Children =
            {
                Text("Read session history across all projects in this profile. Statistics are stored locally. Choosing a shorter range does not remove existing data."),
                options,
            },
        };
        if (!await LibraryWindow.AskAsync(this, "Session history", content, "Read history")) return;
        if (options.SelectedItem is not Choice<HistoryChoice> choice)
            throw new InvalidOperationException("Choose a date range before reading history.");
        await _service.ChooseHistoryAsync(choice.Value, token);
    }

    private async Task ChangeHistoryAsync(Func<CancellationToken, Task> action)
    {
        if (_changingHistory) return;
        _changingHistory = true;
        _read.IsEnabled = _pause.IsEnabled = _stop.IsEnabled = false;
        try
        {
            await action(_lifetime.Token);
            Tick(force: true);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { _notice.Text = ex.Message; }
        finally
        {
            _changingHistory = false;
            _read.IsEnabled = _pause.IsEnabled = _stop.IsEnabled = true;
        }
    }

    internal static StatisticsRequest Request(string period, string? projectId) => new()
    {
        Period = period, Filter = new StatisticsFilter { Project = projectId }, Limit = 15,
        Comparison = period == "all" ? StatisticsComparison.None : StatisticsComparison.PreviousPeriod,
    };

    private async Task RefreshAsync(bool clear)
    {
        _query?.Cancel();
        using var source = _query = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var request = Request((_period.SelectedItem as Choice<string>)?.Value ?? "30d", _scope.SelectedIndex == 0 ? _project?.Id : null);
        var kind = _rank.SelectedIndex switch { 1 => "tools", 2 => "sessions", 3 => "projects", _ => "models" };
        var by = _measure.SelectedIndex switch { 1 => "time", 2 => "calls", _ => "tokens" };
        if (clear)
        {
            _content.Children.Clear();
            _notice.Text = "Loading statistics…";
        }
        try
        {
            var summary = await _service.Queries.SummaryAsync(request, source.Token);
            var top = await _service.Queries.TopAsync(request, kind, by, source.Token);
            if (source.IsCancellationRequested || source != _query) return;
            if (request.Filter.Project is not null && (summary.Query.IgnoredFilters.Contains("project") || top.Query.IgnoredFilters.Contains("project")))
                throw new InvalidOperationException("The selected metrics cannot be limited to this project.");
            _summary = summary;
            _top = top;
            RenderResults();
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (source != _query || source.IsCancellationRequested) return;
            _content.Children.Clear();
            _notice.Text = $"Statistics could not be read. {ex.Message}";
        }
        finally { if (source == _query) _query = null; }
    }
}
