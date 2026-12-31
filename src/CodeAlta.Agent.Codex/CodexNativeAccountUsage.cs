using System.Globalization;
using System.Text.Json;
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
        try { if (options.ResolveLaunchAsync is null) CodexConnectionFactory.ResolveExecutable(options.Command); }
        catch (InvalidOperationException) { return AgentSubscriptionUsageReading.NoTool; }
        await using var client = await CodexConnectionFactory.ConnectAsync(options, null, cancellationToken, accountProbe: true).ConfigureAwait(false);
        var drain = DrainAsync(client, cancellationToken);
        try
        {
            var account = await client.AccountReadAsync(new(), cancellationToken).ConfigureAwait(false);
            if (account.Account is null) return AgentSubscriptionUsageReading.ToolNotSignedIn;
            if (account.Account is not Account.ChatgptAccount) return AgentSubscriptionUsageReading.NotAvailable;
            var response = await client.AccountRateLimitsReadAsync(new(), cancellationToken).ConfigureAwait(false);
            return ReadLimits(response);
        }
        finally { await client.DisposeAsync().ConfigureAwait(false); await drain.ConfigureAwait(false); }
    }

    private static AgentSubscriptionUsageReading ReadLimits(GetAccountRateLimitsResponse response)
    {
        var limits = new List<AgentSubscriptionLimit>();
        var plan = response.RateLimits?.PlanType;
        if (response.RateLimitsByLimitId is { Count: > 0 } buckets)
        {
            // Only the map key is required. The server may omit limitId and limitName in each bucket.
            foreach (var (id, snapshot) in buckets.OrderBy(static bucket => bucket.Key != "codex"))
                AddBucket(id, snapshot, snapshot.LimitName ?? (id == "codex" ? null : id));
        }
        else if (response.RateLimits is { } single)
            AddBucket(single.LimitId ?? "codex", single, single.LimitName);

        if (limits.Count == 0) return AgentSubscriptionUsageReading.NotAvailable;
        var planId = plan is { } value && value != PlanType.UnrecognizedValue
            ? JsonSerializer.SerializeToElement(value, CodexProtocolJsonContext.Default.PlanType).GetString() : null;
        return new(AgentSubscriptionUsageReading.Ok, new(planId, limits, DateTimeOffset.UtcNow));

        void AddBucket(string id, RateLimitSnapshot snapshot, string? name)
        {
            plan ??= snapshot.PlanType;
            AddWindow(snapshot.Primary, id + ":primary", name);
            AddWindow(snapshot.Secondary, id + ":secondary", name);
            if (snapshot.Credits is not { } credits) return;
            double? remaining = double.TryParse(credits.Balance, NumberStyles.Float, CultureInfo.InvariantCulture, out var balance)
                && double.IsFinite(balance) && balance >= 0 ? balance : null;
            if (credits.Unlimited || remaining is not null)
                limits.Add(new(id + ":credits", name, Unit: "credits", Unlimited: credits.Unlimited, Remaining: remaining));
        }

        void AddWindow(RateLimitWindow? window, string id, string? name)
        {
            if (window is null) return;
            limits.Add(new(id, name, window.UsedPercent, window.ResetsAt is { } reset && reset is >= -62135596800 and <= 253402300799
                ? DateTimeOffset.FromUnixTimeSeconds(reset) : null, window.WindowDurationMins));
        }
    }

    private static async Task DrainAsync(CodexClient client, CancellationToken token)
    {
        try { await foreach (var _ in client.Messages.ReadAllAsync(token).ConfigureAwait(false)) { } }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
    }
}
