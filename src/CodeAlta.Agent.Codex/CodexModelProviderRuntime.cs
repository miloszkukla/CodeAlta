using System.Text.RegularExpressions;
using CodeAlta.Agent.Runtime;
using CodeAlta.Agent.Runtime.Compaction;
using CodeAlta.Codex;

namespace CodeAlta.Agent.Codex;

/// <summary>Runs coding sessions through the installed Codex CLI's app-server.</summary>
public sealed class CodexModelProviderRuntime : IAgentModelProviderRuntime, IModelProviderModelCatalog
{
    /// <summary>The configuration provider type and journal protocol family.</summary>
    public const string ProviderType = "codex-app-server";
    private readonly CodexModelProviderRuntimeOptions _options;
    private readonly CodexTurnExecutor _executor;

    /// <summary>Creates a runtime without launching Codex.</summary>
    /// <exception cref="ArgumentNullException">Options are null.</exception>
    /// <exception cref="ArgumentException">The provider key is blank.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The control timeout is not positive.</exception>
    public CodexModelProviderRuntime(CodexModelProviderRuntimeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ProviderKey);
        if (options.ControlTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options), "Control timeout must be positive.");
        _options = options;
        _executor = new(options);
        Descriptor = new(new(options.ProviderKey.Trim()), options.DisplayName ?? options.ProviderKey.Trim(), ProviderType)
        {
            IsEnabled = options.IsEnabled, IsDefault = options.IsDefault, SortModels = options.SortModels,
            DefaultModelId = options.SingleModelId ?? options.DefaultModelId, DefaultReasoningEffort = options.DefaultReasoningEffort,
        };
        RuntimeDescriptor = new()
        {
            ProtocolFamily = ProviderType, ProviderKey = Descriptor.ProviderId.Value, DisplayName = Descriptor.DisplayName,
            TransportKind = AgentTransportKind.CodexAppServer, IsDefault = options.IsDefault,
            Profile = new() { SupportsReasoningEffort = true, SupportsToolResultImages = true },
            Compaction = AgentCompactionSettings.Default with { Enabled = false },
        };
    }
    /// <inheritdoc />
    public ModelProviderDescriptor Descriptor { get; }
    /// <inheritdoc />
    public ModelProviderRuntimeDescriptor RuntimeDescriptor { get; }
    /// <inheritdoc />
    public IModelProviderModelCatalog? ModelCatalog => this;
    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken = default) { cancellationToken.ThrowIfCancellationRequested(); return Task.CompletedTask; }
    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken = default) { cancellationToken.ThrowIfCancellationRequested(); return _executor.ShutdownAsync(); }
    /// <inheritdoc />
    public IModelProviderTurnExecutor CreateTurnExecutor() => _executor;
    /// <inheritdoc />
    public AgentRuntimeProviderRegistration CreateProviderRegistration() => new() { Provider = RuntimeDescriptor, TurnExecutor = _executor, ModelCatalog = this };
    /// <inheritdoc />
    public ValueTask DisposeAsync() => _executor.DisposeAsync();

    /// <inheritdoc />
    public async Task<ModelProviderProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
    {
        if (!Descriptor.IsEnabled) return new() { ProviderId = Descriptor.ProviderId, Availability = ModelProviderAvailability.Disabled };
        try
        {
            await using var client = await CodexConnectionFactory.ConnectAsync(_options, null, cancellationToken).ConfigureAwait(false);
            var drain = DrainAsync(client, cancellationToken);
            try
            {
                var account = await client.AccountReadAsync(new(), cancellationToken).ConfigureAwait(false);
                var models = await ReadModelsAsync(client, cancellationToken).ConfigureAwait(false);
                return new() { ProviderId = Descriptor.ProviderId, Models = models,
                    Availability = account.RequiresOpenaiAuth && account.Account is null ? ModelProviderAvailability.Failed : ModelProviderAvailability.Ready,
                    SelectedModelId = Descriptor.DefaultModelId, SelectedReasoningEffort = Descriptor.DefaultReasoningEffort,
                    StatusMessage = account.RequiresOpenaiAuth && account.Account is null ? "Sign in with the Codex CLI, then refresh providers." : "Codex app-server is ready.",
                    ErrorCategory = account.RequiresOpenaiAuth && account.Account is null ? "codex-app-server-signed-out" : null };
            }
            finally { await client.DisposeAsync().ConfigureAwait(false); await drain.ConfigureAwait(false); }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or CodexRpcException)
        {
            return new() { ProviderId = Descriptor.ProviderId, Availability = ModelProviderAvailability.Failed, StatusMessage = "Codex app-server could not be inspected. Check its executable and profile.", ErrorCategory = "codex-app-server-unavailable" };
        }
    }
    /// <inheritdoc />
    public async Task<IReadOnlyList<AgentModelInfo>> ListModelsAsync(ModelProviderRuntimeDescriptor provider, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        await using var client = await CodexConnectionFactory.ConnectAsync(_options, null, cancellationToken).ConfigureAwait(false);
        var drain = DrainAsync(client, cancellationToken);
        try { return await ReadModelsAsync(client, cancellationToken).ConfigureAwait(false); }
        finally { await client.DisposeAsync().ConfigureAwait(false); await drain.ConfigureAwait(false); }
    }
    private async Task<IReadOnlyList<AgentModelInfo>> ReadModelsAsync(CodexClient client, CancellationToken token)
    {
        var result = new List<AgentModelInfo>();
        string? cursor = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        do
        {
            var page = await client.ModelListAsync(new() { Cursor = cursor, Limit = 100 }, token).ConfigureAwait(false);
            foreach (var model in page.Data)
            {
                if (model.Hidden || _options.SingleModelId is { } single && model.ModelValue != single) continue;
                if (_options.ModelsIncludeRegex is { Length: > 0 } filter && !Regex.IsMatch(model.ModelValue, filter, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))) continue;
                result.Add(new(model.ModelValue, model.DisplayName, model.Description, ProviderType,
                    Enum.TryParse<AgentReasoningEffort>(model.DefaultReasoningEffort, true, out var effort) ? effort : null,
                    model.SupportedReasoningEfforts.Select(static option => Enum.TryParse<AgentReasoningEffort>(option.ReasoningEffort, true, out var value) ? (AgentReasoningEffort?)value : null)
                        .Where(static value => value.HasValue).Select(static value => value.GetValueOrDefault()).Distinct().ToArray()));
            }
            cursor = page.NextCursor;
            if (cursor is not null && !seen.Add(cursor)) throw new IOException("Codex returned a repeated model cursor.");
        } while (cursor is not null);
        return result;
    }
    private static async Task DrainAsync(CodexClient client, CancellationToken token)
    {
        try { await foreach (var _ in client.Messages.ReadAllAsync(token).ConfigureAwait(false)) { } }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
    }
}
