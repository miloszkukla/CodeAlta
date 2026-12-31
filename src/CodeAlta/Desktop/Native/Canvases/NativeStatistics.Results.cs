using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using CodeAlta.Plugin.Statistics.Query;

namespace CodeAlta.Desktop.Native;

internal sealed partial class NativeStatistics
{
    private static readonly IBrush Accent = Brush.Parse("#90adff");
    private static readonly IBrush Muted = Brush.Parse("#b4bacc");
    private static readonly IBrush Surface = Brush.Parse("#1d2027");
    private static readonly IBrush Outline = Brush.Parse("#323641");

    private void RenderResults()
    {
        if (_summary is not { } summary || _top is not { } top) return;
        _content.Children.Clear();
        var header = summary.Query;
        var coverage = header.Coverage;
        var comparable = coverage.Complete && header.CompareFrom is not null &&
            (coverage.CompleteFrom is null || string.CompareOrdinal(header.CompareFrom, coverage.CompleteFrom) >= 0);
        var notices = new List<string> { $"{header.From} – {header.To} ({header.TimeZone})" };
        if (!coverage.Complete)
            notices.Add(coverage.CompleteFrom is { } from ? $"Partial history before {from}" : "Partial history");
        if (coverage.UnavailableSavedMetrics.Count > 0) notices.Add("Some metrics are unavailable for saved sessions");
        if (coverage.UnverifiedSavedSessions > 0) notices.Add($"{coverage.UnverifiedSavedSessions:N0} unverified saved sessions");
        if (summary.DataUpdatedAt is { } updated) notices.Add($"Updated {updated.ToLocalTime():g}");
        _notice.Text = string.Join("  ·  ", notices);

        var tiles = new UniformGrid { Columns = 4 };
        foreach (var id in new[] { "sessions", "tokens", "active-time", "tool-calls" })
        {
            if (summary.Tiles.FirstOrDefault(t => t.Id == id) is not { } tile) continue;
            var caption = Text(Label(id), 13, bold: true);
            caption.Foreground = id == _metric ? Accent : Muted;
            var amount = Text(Format(tile.Value, tile.Unit), 21, bold: true);
            var contents = new StackPanel { Spacing = 5, Children = { caption, amount } };
            if (comparable && tile.Change is { } change)
            {
                var previous = Text($"{(change > 0 ? "+" : "")}{change:P0} vs previous period", 12);
                previous.Foreground = Muted;
                contents.Children.Add(previous);
            }
            var button = new Button
            {
                Padding = new Thickness(14), Margin = new Thickness(3), CornerRadius = new CornerRadius(8),
                Background = Surface, BorderBrush = id == _metric ? Accent : Outline, BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left, VerticalContentAlignment = VerticalAlignment.Top,
                Content = contents,
            };
            button.Click += (_, _) => { _metric = id; RenderResults(); };
            tiles.Children.Add(button);
        }
        _content.Children.Add(tiles);

        if (summary.Tiles.Count > 0) _content.Children.Add(Chart(summary));
        if (summary.Costs.Count > 0)
            _content.Children.Add(Text("Recorded cost    " + string.Join("    ·    ", summary.Costs.Select(t => $"{t.Value:N4} {t.Unit}")), 14));

        _content.Children.Add(_rankingHeader);
        _content.Children.Add(Rankings(top));
    }

    private Border Chart(SummaryResult summary)
    {
        var metric = summary.Tiles.FirstOrDefault(t => t.Id == _metric) ?? summary.Tiles[0];
        var select = new ComboBox
        {
            Width = 214, ItemsSource = summary.Tiles.Select(t => new Choice<string>(Label(t.Id), t.Id)).ToList(),
            SelectedIndex = summary.Tiles.ToList().IndexOf(metric),
        };
        select.SelectionChanged += (_, _) =>
        {
            if (select.SelectedItem is Choice<string> item && item.Value != _metric)
            {
                _metric = item.Value;
                RenderResults();
            }
        };
        var total = $"{Label(metric.Id)} · {Format(metric.Value, metric.Unit)}";
        var value = Text(total, 16, bold: true);
        var chart = new StackPanel { Spacing = 12, Children = { Split(value, select) } };
        var max = metric.Spark.DefaultIfEmpty().Max();
        var count = Math.Min(metric.Spark.Count, summary.Buckets.Count);
        if (max <= 0 || count == 0)
        {
            chart.Children.Add(Text("No activity for this metric in the selected period."));
            return Panel(chart);
        }

        const int height = 118;
        var bars = new UniformGrid { Rows = 1, Columns = count, Height = height };
        for (var index = 0; index < count; index++)
        {
            var number = metric.Spark[index];
            var description = $"{summary.Buckets[index].Label} · {Label(metric.Id)} · {Format(number, metric.Unit)}";
            var bar = new Border
            {
                Background = number > 0 ? Accent : Outline, CornerRadius = new CornerRadius(2, 2, 0, 0),
                Height = Math.Max(2, height * number / max), VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(count <= 40 ? 2 : 0.5, 0), MaxWidth = 64,
            };
            var slot = new Border { Background = Brushes.Transparent, Child = bar };
            ToolTip.SetTip(slot, description);
            slot.PointerEntered += (_, _) => { value.Text = description; bar.Background = Brushes.White; };
            slot.PointerExited += (_, _) => { value.Text = total; bar.Background = number > 0 ? Accent : Outline; };
            bars.Children.Add(slot);
        }
        chart.Children.Add(bars);
        chart.Children.Add(Split(Text(summary.Buckets[0].Label, 12), Text(summary.Buckets[count - 1].Label, 12)));
        return Panel(chart);
    }

    private static Border Rankings(TopResult result)
    {
        if (result.Rows.Count == 0) return Panel(Text("No matching activity in the selected period."));
        var rows = new StackPanel { Spacing = 12 };
        var maximum = Math.Max(1, result.Rows.Max(row => row.Value));
        for (var index = 0; index < result.Rows.Count; index++)
        {
            var entry = result.Rows[index];
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("28,2*,*,128,70"), ColumnSpacing = 10 };
            var name = Text(entry.Label);
            name.TextWrapping = TextWrapping.NoWrap;
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            ToolTip.SetTip(name, string.IsNullOrWhiteSpace(entry.Detail) ? entry.Label : $"{entry.Label} · {entry.Detail}");
            var amount = Text(Format(entry.Value, result.Unit), bold: true);
            amount.HorizontalAlignment = HorizontalAlignment.Right;
            var share = Text($"{entry.Share:P1}", 12);
            share.HorizontalAlignment = HorizontalAlignment.Right;
            share.Foreground = Muted;
            Add(row, Text($"{index + 1}", 12), 0);
            Add(row, name, 0, 1);
            Add(row, new ProgressBar { Height = 6, Foreground = Accent, Maximum = maximum, Value = entry.Value, VerticalAlignment = VerticalAlignment.Center }, 0, 2);
            Add(row, amount, 0, 3);
            Add(row, share, 0, 4);
            rows.Children.Add(row);
        }
        if (result.Truncated) rows.Children.Add(Text($"Top {result.Rows.Count:N0} of {result.TotalRows:N0}", 12));
        return Panel(rows);
    }

    private static string Label(string id) =>
        string.IsNullOrEmpty(id) ? "" : char.ToUpperInvariant(id[0]) + id[1..].Replace('-', ' ');

    internal static string Format(double value, string unit) => unit switch
    {
        "ms" when value >= 3_600_000 => $"{Math.Floor(value / 3_600_000):N0} h {Math.Floor(value % 3_600_000 / 60_000):0} min",
        "ms" when value >= 60_000 => $"{Math.Floor(value / 60_000):0} min {Math.Floor(value % 60_000 / 1_000):0} s",
        "ms" when value >= 1_000 => $"{value / 1_000:0.#} s",
        "ms" => $"{value:N0} ms",
        "bytes" when value >= 1_048_576 => $"{value / 1_048_576:N1} MiB",
        "bytes" when value >= 1_024 => $"{value / 1_024:N1} KiB",
        "bytes" => $"{value:N0} B",
        _ => $"{value:N0}",
    };

    private static TextBlock Text(string text, double fontSize = 13, bool bold = false) => new()
    {
        Text = text, FontSize = fontSize, FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal,
        TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
    };

    private static Border Panel(Control child) => new()
    {
        Background = Surface, BorderBrush = Outline, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
        Padding = new Thickness(14), Child = child,
    };

    private static Grid Split(Control left, Control right)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
        Add(grid, left, 0);
        Add(grid, right, 0, 1);
        return grid;
    }

    private static StackPanel Row(params Control[] controls)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var control in controls) row.Children.Add(control);
        return row;
    }

    private static void Add(Grid grid, Control element, int row, int column = 0)
    {
        Grid.SetRow(element, row);
        Grid.SetColumn(element, column);
        grid.Children.Add(element);
    }
}
