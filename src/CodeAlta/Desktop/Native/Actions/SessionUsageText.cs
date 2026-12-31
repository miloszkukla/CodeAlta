using System.Globalization;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Native;

internal static class SessionUsageText
{
    internal static string Describe(SessionUsageResponse response)
    {
        var lines = new List<string>();
        var observed = response.Observation;
        if (response.CurrentSession is { } summary)
        {
            Operation("Session history", summary.Operation);
            foreach (var cost in summary.Costs) lines.Add($"Cost   {cost.Cost} {cost.CostUnit}".TrimEnd());
        }
        else if (observed?.SessionTotal is { } totals)
        {
            lines.Add($"Session total   {Count(totals.TotalTokens)} tokens");
            lines.Add($"Input   {Count(totals.InputTokens)}     Output   {Count(totals.OutputTokens)}");
            lines.Add($"Cached input   {Count(totals.CachedInputTokens)}     Reasoning   {Count(totals.ReasoningTokens)}");
        }
        if (observed?.LastOperation is { } operation) Operation("Last operation", operation);
        if (observed?.RateLimits is { } rates)
        {
            Heading($"Rate limits · {rates.Name ?? "Provider"} {rates.PlanType}".TrimEnd());
            Rate("Primary", rates.Primary);
            Rate("Secondary", rates.Secondary);
        }
        if (observed is { HadInvalidValues: true } or { HadOmittedData: true } || response.OmittedUsageEvents is not (null or "0"))
            lines.Add("Some usage data was omitted.");
        if (lines.Count == 0) lines.Add(response.Status is "ok" or "no_observation" or "saved_session"
            ? "No token or cost data was reported for this session."
            : $"Usage unavailable ({response.Status}).");
        return string.Join(Environment.NewLine, lines);

        void Heading(string label)
        {
            if (lines.Count > 0) lines.Add("");
            lines.Add(label);
        }

        void Operation(string title, SessionUsageOperation usage)
        {
            Heading(usage.Model is null ? title : $"{title} · {usage.Model} {usage.ReasoningEffort}".TrimEnd());
            lines.Add($"Input   {Count(usage.InputTokens)}     Output   {Count(usage.OutputTokens)}     Reasoning   {Count(usage.ReasoningTokens)}");
            if (usage.CachedInputTokens is not null) lines.Add($"Cached input   {Count(usage.CachedInputTokens)}");
            if (usage.CacheReadTokens is not null || usage.CacheWriteTokens is not null)
                lines.Add($"Cache read   {Count(usage.CacheReadTokens)}     Cache write   {Count(usage.CacheWriteTokens)}");
            if (usage.Cost is not null) lines.Add($"Cost   {usage.Cost} {usage.CostUnit}".TrimEnd());
        }

        void Rate(string label, SessionUsageRateWindow? rate)
        {
            if (rate is null) return;
            var reset = DateTimeOffset.TryParse(rate.ResetsAt, out var time) ? $" · resets {time.ToLocalTime():g}" : "";
            lines.Add($"{label}   {rate.UsedPercent?.ToString() ?? "—"}%{reset}");
        }
    }

    private static string Count(string? tokens)
        => long.TryParse(tokens, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value.ToString("N0") : "—";
}
