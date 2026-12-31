using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Native;

/// <summary>The Search canvas and keyboard search share the index and scope of the window that opened them.</summary>
internal sealed partial class NativeSearchWindow : Window
{
    private sealed record Choice(string Name, string? Id = null)
    {
        public override string ToString() => Name;
    }

    private readonly LocalSearchService _search;
    private readonly Func<Window, Task> _settings;
    private readonly HashSet<string> _commands;
    private readonly string _epoch;
    private readonly string? _space;
    private readonly Dictionary<string, NativeProject> _projects;
    private CancellationTokenSource? _pending;
    private bool _changing;

    internal NativeSearchWindow(LocalSearchService search, string epoch, NativeWorkspace workspace, string? space,
        Func<Window, Task> settings, string? initialQuery, IEnumerable<string> commandIds)
    {
        _commands = commandIds.Select(id => "command:" + id).ToHashSet(StringComparer.Ordinal);
        _search = search;
        _settings = settings;
        _epoch = epoch;
        _space = space;
        _projects = workspace.InSpace(space).Projects.ToDictionary(p => p.Id, StringComparer.Ordinal);
        InitializeComponent();
        Choices(Kind, [new("All content")]);
        Choices(Project, [new("All projects"), .. _projects.Values.Select(p => new Choice(p.Name, p.Id))]);
        Choices(Mode, [new("Automatic", "auto"), new("Words", "words"), new("Meaning", "meaning")]);
        Choices(Order, [new("Relevance"), new("Recent first", "recent"), new("Newest", "newest")]);
        Sections.SelectedIndex = initialQuery is null ? 0 : 1;
        Query.Text = initialQuery;
        Opened += (_, _) =>
        {
            Sections.SelectionChanged += (_, e) =>
            {
                if (e.Source == Sections && !_changing) _ = LoadAsync();
            };
            foreach (var filter in new[] { Kind, Project, Mode, Order })
                filter.SelectionChanged += (_, e) =>
                {
                    if (e.Source == filter && !_changing && Sections.SelectedIndex == 1) _ = LoadAsync();
                };
            _ = LoadAsync();
            if (initialQuery is not null) { Query.Focus(); Query.SelectAll(); }
        };
        Closed += (_, _) => _pending?.Cancel();
    }

    private static void Choices(ComboBox control, Choice[] options)
    {
        var current = Id(control);
        control.ItemsSource = options;
        control.SelectedItem = options.FirstOrDefault(o => o.Id == current) ?? options[0];
    }

    private static string? Id(ComboBox control) => (control.SelectedItem as Choice)?.Id;

    private void Refresh(object? sender, RoutedEventArgs e) => _ = LoadAsync();
    private void Done(object? sender, RoutedEventArgs e) => Close();
    private void Submit(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; _ = LoadAsync(); }
    }

    private async void Settings(object? sender, RoutedEventArgs e)
    {
        try { await _settings(this); if (IsVisible) await LoadAsync(); }
        catch (Exception) { Notice.Text = "Could not open search settings."; }
    }

    private async Task LoadAsync()
    {
        _pending?.Cancel();
        using var request = _pending = new CancellationTokenSource();
        var token = request.Token;
        Notice.Text = "Loading…";
        try
        {
            var section = Sections.SelectedIndex;
            if (section == 2)
            {
                var activity = await _search.ActivityAsync(new(_epoch), token);
                token.ThrowIfCancellationRequested();
                Check(activity.Status);
                Activity(activity);
                return;
            }
            if (section == 0 || Kind.Items.Count == 1)
            {
                var data = await _search.OverviewAsync(new(_epoch, _space), token);
                token.ThrowIfCancellationRequested();
                Check(data.Status);
                if (section == 0)
                {
                    var status = await _search.StatusAsync(new(_epoch), token);
                    token.ThrowIfCancellationRequested();
                    Overview(data);
                    if (status.Settings?.Enabled == false)
                        Notice.Text = "Indexing is disabled. Choose Index and models to enable it.";
                    else if (status.Status == "ok" && (status.Busy || !status.Ready))
                        Notice.Text += "    ·    Indexing in progress. Refresh to see new items.";
                    return;
                }
                SetKinds(data);
            }
            var term = Query.Text?.Trim() ?? "";
            var kind = Id(Kind);
            var project = Id(Project);
            Results.ItemsSource = null;
            if (term.Length == 0 && kind is null)
            {
                Notice.Text = "Enter a search term or choose a content kind to browse the index.";
                return;
            }
            var response = term.Length == 0
                ? await _search.BrowseAsync(new(_epoch, kind, _space, project, 100), token)
                : await _search.QueryAsync(new(_epoch, term, kind is null ? null : [kind], _space, project, 100, false, Id(Mode), Id(Order)), token);
            token.ThrowIfCancellationRequested();
            Check(response.Status);
            Results.ItemsSource = response.Hits;
            Results.SelectedIndex = response.Hits.Count > 0 ? 0 : -1;
            var count = response.Truncated ? $"First {response.Hits.Count} matches" : Quantity(response.Hits.Count, "match", "matches");
            Notice.Text = term.Length == 0 ? $"{count} · newest first" :
                response.Meaning == "off" && Id(Mode) == "meaning" ? "Enable search by meaning under Index and models." :
                $"{count} · {response.Milliseconds} ms · Search by meaning is {response.Meaning}";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception failure)
        {
            if (!token.IsCancellationRequested)
                Notice.Text = failure is InvalidOperationException ? failure.Message : "Could not read the search index. Refresh and try again.";
        }
        finally { if (_pending == request) _pending = null; }
    }

    private static void Check(string status)
    {
        if (status != "ok") throw new InvalidOperationException(status == "disabled"
            ? "Enable search under Index and models." : $"Search is unavailable ({status}).");
    }

    private static string Quantity(int count, string singular, string? plural = null) =>
        $"{count:N0} {(count == 1 ? singular : plural ?? singular + "s")}";

    private void SetKinds(LocalSearchOverviewResponse data)
    {
        _changing = true;
        try { Choices(Kind, [new("All content"), .. data.Items.Keys.Order().Select(k => new Choice(k, k))]); }
        finally { _changing = false; }
    }

    private void Overview(LocalSearchOverviewResponse data)
    {
        SetKinds(data);
        Counts.Text = $"{Quantity(data.Sessions, "session")}    ·    {Quantity(data.Chunks, "passage")}    ·    {Quantity(data.Recent, "item")} in the last week";
        Coverage.Text = data.Meaning is { } coverage
            ? $"Search by meaning covers {coverage.Embedded:N0} of {coverage.Chunks:N0} passages."
            : "Search by words is available without a local model.";
        Bars(Turns, data.Days.Select(day => (day.Day, day.Turns)));
        Kinds.Children.Clear();
        foreach (var (kind, count) in data.Items.OrderByDescending(pair => pair.Value))
        {
            var button = new Button { Content = $"{kind}  ·  {count:N0}", Margin = new Thickness(0, 0, 6, 6) };
            button.Click += (_, _) => Browse(kind);
            Kinds.Children.Add(button);
        }
        Projects.Children.Clear();
        foreach (var (id, count) in data.Projects.OrderByDescending(pair => pair.Value))
        {
            if (!_projects.TryGetValue(id, out var project)) continue;
            var button = new Button { Content = $"{project.Name}  ·  {count:N0}", Classes = { "flat" } };
            button.Click += (_, _) => Browse("message", id);
            Projects.Children.Add(button);
        }
        if (Projects.Children.Count == 0) Projects.Children.Add(Label("No indexed projects in this space."));
        Sources.Children.Clear();
        foreach (var source in data.Sources)
        {
            var when = source.LastCheck is { } check ? check.LocalDateTime.ToString("g", CultureInfo.CurrentCulture) : "Pending";
            Sources.Children.Add(Label($"{source.Family} · {Quantity(source.Sources, "source")} · {when}" +
                (source.Failed > 0 ? $"\n{source.Failed} failed · {source.LastError}" : "")));
        }
        Notice.Text = $"Full index size · {data.Kilobytes / 1024d:N1} MB";
    }

    private void Browse(string kind, string? project = null)
    {
        _changing = true;
        try
        {
            Query.Text = "";
            Kind.SelectedItem = Kind.Items.OfType<Choice>().FirstOrDefault(c => c.Id == kind) ?? Kind.Items[0];
            Project.SelectedItem = Project.Items.OfType<Choice>().FirstOrDefault(c => c.Id == project) ?? Project.Items[0];
            Sections.SelectedIndex = 1;
        }
        finally { _changing = false; }
        Query.Focus();
        _ = LoadAsync();
    }

    private void Activity(LocalSearchActivityResponse data)
    {
        static string Time(int? milliseconds) => milliseconds is null ? "—" : $"{milliseconds:N0} ms";
        Totals.Text = $"{Quantity(data.Searches, "search", "searches")}    ·    {data.Empty:N0} without matches    ·    {Quantity(data.Tokens, "token")}";
        Timing.Text = $"Median duration    ·    Words {Time(data.MedianWordsMilliseconds)}    ·    Meaning {Time(data.MedianMeaningMilliseconds)}";
        Bars(Trend, data.Days.Select(d => (d.Day, d.Window + d.Agent + d.ToolSearch + d.Other)));
        Days.Children.Clear();
        foreach (var day in data.Days.Reverse())
            Days.Children.Add(Label($"{day.Day}    ·    Window {day.Window:N0}    ·    Agent {day.Agent:N0}    ·    Tool {day.ToolSearch:N0}    ·    Other {day.Other:N0}    ·    Empty {day.Empty:N0}"));
        Notice.Text = "Activity counts cover the profile. Search terms are excluded.";
    }

    private static TextBlock Label(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };

    private static void Bars(StackPanel target, IEnumerable<(string Day, int Count)> days)
    {
        target.Children.Clear();
        // The store only returns active days. Keep gaps, so a quiet week is visible in the chart.
        var points = days.ToDictionary(d => DateOnly.ParseExact(d.Day, "yyyy-MM-dd", CultureInfo.InvariantCulture), d => d.Count);
        if (points.Count == 0) { target.Children.Add(Label("No activity recorded.")); return; }
        var end = points.Keys.Max();
        var length = Math.Clamp(end.DayNumber - points.Keys.Min().DayNumber + 1, 7, 90);
        var start = end.AddDays(1 - length);
        var chart = new UniformGrid { Rows = 1, Columns = length, Height = 96 };
        var max = points.Where(p => p.Key >= start).Max(p => p.Value);
        var accent = Brush.Parse("#90ADFF");
        for (var index = 0; index < length; index++)
        {
            var day = start.AddDays(index);
            var count = points.GetValueOrDefault(day);
            var bar = new Border
            {
                Background = accent, VerticalAlignment = VerticalAlignment.Bottom, MaxWidth = 34,
                Margin = new Thickness(1, 0), Height = Math.Max(2, 96d * count / Math.Max(1, max)),
            };
            ToolTip.SetTip(bar, $"{day:d} · {count:N0}");
            chart.Children.Add(bar);
        }
        target.Children.Add(chart);
        target.Children.Add(Label($"{start:d} – {end:d}    ·    Daily peak {max:N0}"));
    }

    private void Selected(object? sender, SelectionChangedEventArgs e)
    {
        var item = Results.SelectedItem as LocalSearchHit;
        HitTitle.Text = item?.Title;
        HitDetail.Text = item is null ? "" : item.At == DateTimeOffset.UnixEpoch ? item.Kind :
            $"{item.Kind} · {item.At.LocalDateTime:g} · {item.Match}";
        Snippet.Text = item?.Snippet;
        Excerpt.ScrollToHome();
        OpenCommand.IsVisible = item is { Kind: "command" } && _commands.Contains(item.Ref);
        OpenSession.IsVisible = item?.SessionId is not null;
        OpenProject.IsVisible = item?.ProjectId is { } id && _projects.ContainsKey(id);
    }

    private void ChooseCommand(object? sender, RoutedEventArgs e)
    {
        if (Results.SelectedItem is LocalSearchHit { Kind: "command" } hit && _commands.Contains(hit.Ref)) Close(hit);
    }

    private void ChooseSession(object? sender, RoutedEventArgs e)
    {
        if (Results.SelectedItem is LocalSearchHit { SessionId: not null } hit) Close(hit);
    }

    private void ChooseProject(object? sender, RoutedEventArgs e)
    {
        if (Results.SelectedItem is LocalSearchHit { ProjectId: not null } hit) Close(hit with { SessionId = null });
    }
}
