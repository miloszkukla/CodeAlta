using System.Globalization;
using Avalonia.Controls;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Fleet.Protocol.Api;

namespace CodeAlta.Desktop.Native;

internal sealed partial class NativeServerAdmin
{
    private FleetStatisticsRequest? _statistics;

    internal static FleetStatisticsRequest StatisticsQuery(string expectedEpoch, string linkId, DateTime first, DateTime last,
        string zone, string[] dimensions)
    {
        if (first.Date > last.Date) throw new NativeServerException("The first day must be on or before the last day.");
        if (dimensions.Length > 3 || dimensions.Distinct().Count() != dimensions.Length ||
            dimensions.Any(d => !StatisticsGroupBy.All.Contains(d)) || dimensions.Contains("day") && dimensions.Contains("month"))
            throw new NativeServerException("Choose up to three dimensions, including at most one time interval.");
        static string Day(DateTime date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return new(expectedEpoch, linkId, Day(first), Day(last), zone, dimensions);
    }

    private async Task FilterStatisticsAsync(LibraryWindow view)
    {
        if (_statistics is not { } current) return;
        static CalendarDatePicker Day(string day) => new() { SelectedDate = DateTime.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture) };
        var first = Day(current.From);
        var last = Day(current.To);
        var zone = Choices(new[] { TimeZoneInfo.Local.Id, "UTC" }.Distinct(), current.TimeZone);
        var dimensions = StatisticsGroupBy.All.Select(d => new CheckBox { Content = d, IsChecked = current.GroupBy?.Contains(d) == true }).ToArray();
        if (!await AskAsync(view, "My fleet usage", "Apply", [Field("First day", first), Field("Last day (inclusive)", last),
            Field("Time zone", zone), Label("Group by up to three dimensions. Clear all for totals only."), .. dimensions])) return;
        if (first.SelectedDate is not { } from || last.SelectedDate is not { } to) throw new NativeServerException("Choose both dates.");
        _statistics = StatisticsQuery(epoch, Server.Id, from.Date, to.Date, Selected(zone),
            StatisticsGroupBy.All.Where((_, i) => dimensions[i].IsChecked == true).ToArray());
    }

    private async Task<IReadOnlyList<LibraryEntry>> StatisticsAsync(CancellationToken token)
    {
        _statistics ??= StatisticsQuery(epoch, Server.Id, DateTime.Today.AddDays(-29), DateTime.Today, TimeZoneInfo.Local.Id, ["machine"]);
        var result = await service.StatisticsAsync(_statistics, token);
        Check(result.Status);
        if (result.View is not { } view || view.LinkId != Server.Id) throw new NativeServerException("No statistics for this link.");
        return StatisticsRows(view);
    }

    internal static IReadOnlyList<LibraryEntry> StatisticsRows(FleetStatisticsView view)
    {
        static string Usage(FleetStatisticsMeasuresView m) => $"{m.Runs:N0} runs · {m.InputTokens:N0} input · {m.OutputTokens:N0} output";
        static string Measures(FleetStatisticsMeasuresView m) =>
            $"{m.Runs:N0} runs · {m.RunsFailed:N0} failed · {m.ActiveMs / 60_000m:N1} active minutes\n\n" +
            $"{m.Requests:N0} requests · {m.ToolCalls:N0} tool calls · {m.ToolFailures:N0} tool failures\n\n" +
            $"Tokens · {m.InputTokens:N0} input · {m.OutputTokens:N0} output · {m.ReasoningTokens:N0} reasoning\n\n" +
            $"Cache · {m.CacheReadTokens:N0} read · {m.CacheWriteTokens:N0} written\n\n" +
            $"Estimated cost · {Display(m.Costs.Select(c => $"{c.Amount:0.######} {c.Unit}"))}";
        var rows = new List<LibraryEntry>
        {
            Row($"My fleet · {view.From} to {view.To}", Usage(view.Totals),
                $"{view.TimeZone} · grouped by {Display(view.GroupBy)}\n\n" +
                (view.Truncated ? "Some groups are omitted. Narrow the date range to see more detail.\n\n" : "") + Measures(view.Totals)),
        };
        foreach (var group in view.Groups)
        {
            var title = string.Join(" · ", new[] { group.Period, group.MachineName ?? group.Machine, group.ProjectName ?? group.Project,
                group.Provider, group.Model }.Where(s => !string.IsNullOrEmpty(s)));
            rows.Add(Row(title.Length == 0 ? "Unspecified" : title, Usage(group.Measures),
                $"{Measures(group.Measures)}\n\n{group.Machine}  {group.Project}"));
        }
        rows.AddRange(view.Machines.Select(m => Row(m.Name, $"{m.Kind} · {m.Sessions} sessions",
            $"{(m.IsThisComputer ? "This computer · " : "")}{m.Id}\n\nLast published · {m.LastPublishedAt ?? "never"}")));
        return rows;
    }
}
