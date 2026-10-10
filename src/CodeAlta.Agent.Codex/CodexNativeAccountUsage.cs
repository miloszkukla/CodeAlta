using System.Globalization;
using CodeAlta.Codex;

namespace CodeAlta.Agent.Codex;

/// <summary>Reads account usage from a short-lived app-server in the configured CLI profile, without starting a coding turn.</summary>
public static class CodexNativeAccountUsage
{
    /// <summary>Reads the configured CLI account and its rate limits.</summary>
    /// <param name="options">Executable and profile options; no CodeAlta credential is imported.</param>
    /// <param name="cancellationToken">Cancels the probe.</param>
    /// <returns>The account's limits or an explicit missing-tool, signed-out or unavailable status.</returns>
    /// <exception cref="ArgumentNullException">Options are null.</exception>
    /// <exception cref="ArgumentException">The profile path is not absolute.</exception>
    /// <exception cref="IOException">The protocol transport fails.</exception>
    /// <exception cref="CodexRpcException">The app-server rejects the probe.</exception>
    /// <exception cref="OperationCanceledException">The probe is canceled.</exception>
    public static async Task<AgentSubscriptionUsageReading> ReadAsync(CodexModelProviderRuntimeOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        CodexConnectionFactory.ValidateProfile(options);
        try { CodexConnectionFactory.ResolveExecutable(options.Command); }
        catch (InvalidOperationException) { return AgentSubscriptionUsageReading.NoTool; }
        await using var client = await CodexConnectionFactory.ConnectAsync(options, null, cancellationToken).ConfigureAwait(false);
        var drain = DrainAsync(client, cancellationToken);
        try
        {
            var account = await client.AccountReadAsync(new(), cancellationToken).ConfigureAwait(false);
            if (account.Account is null) return AgentSubscriptionUsageReading.ToolNotSignedIn;
            if (account.Account is not Account.ChatgptAccount) return AgentSubscriptionUsageReading.NotAvailable;
            var response = await client.AccountRateLimitsReadAsync(new(), cancellationToken).ConfigureAwait(false);
            var snapshots = response.RateLimitsByLimitId is { Count: > 0 } buckets ? buckets.Values.ToArray() : [response.RateLimits];
            var limits = new List<AgentSubscriptionLimit>();
            foreach (var snapshot in snapshots)
            {
                var prefix = snapshot.LimitId ?? "codex";
                AddWindow(snapshot.Primary, prefix + ":primary", snapshot.LimitName);
                AddWindow(snapshot.Secondary, prefix + ":secondary", snapshot.LimitName);
                if (snapshot.Credits is { } credits)
                    limits.Add(new(prefix + ":credits", snapshot.LimitName, Unit: "credits", Unlimited: credits.Unlimited,
                        Remaining: double.TryParse(credits.Balance, NumberStyles.Float, CultureInfo.InvariantCulture, out var balance) && double.IsFinite(balance) ? balance : null));
            }
            return limits.Count == 0 ? AgentSubscriptionUsageReading.NotAvailable : new(AgentSubscriptionUsageReading.Ok,
                new(snapshots.Select(snapshot => snapshot.PlanType?.ToString().ToLowerInvariant()).FirstOrDefault(plan => plan is not null), limits, DateTimeOffset.UtcNow));
            void AddWindow(RateLimitWindow? window, string id, string? name)
            {
                if (window is null) return;
                limits.Add(new(id, name, window.UsedPercent, window.ResetsAt is { } reset && reset is >= -62135596800 and <= 253402300799
                    ? DateTimeOffset.FromUnixTimeSeconds(reset) : null, window.WindowDurationMins));
            }
        }
        finally { await client.DisposeAsync().ConfigureAwait(false); await drain.ConfigureAwait(false); }
    }
    private static async Task DrainAsync(CodexClient client, CancellationToken token)
    {
        try { await foreach (var _ in client.Messages.ReadAllAsync(token).ConfigureAwait(false)) { } }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
    }
}
