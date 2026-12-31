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
    /// <exception cref="ArgumentException">The provider key, profile path or host approval preference is invalid.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The control timeout is not positive.</exception>
    public CodexModelProviderRuntime(CodexModelProviderRuntimeOptions options, ModelProviderDescriptor? descriptor = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ProviderKey);
        if (options.ControlTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options), "Control timeout must be positive.");
        _options = options;
        _executor = new(options);
        Descriptor = descriptor ?? CreateDescriptor(options);
        RuntimeDescriptor = new()
        {
            ProtocolFamily = ProviderType, ProviderKey = Descriptor.ProviderId.Value, DisplayName = Descriptor.DisplayName,
            TransportKind = AgentTransportKind.CodexAppServer, IsDefault = options.IsDefault,
            Profile = new() { SupportsReasoningEffort = true, SupportsToolResultImages = true, PermissionModes = CodexModelProviderRuntimeOptions.HostPermissionModes },
            Compaction = AgentCompactionSettings.Default with { Enabled = false },
        };
    }
    /// <summary>Creates the catalog descriptor without resolving or launching the CLI.</summary>
    /// <param name="options">Provider configuration.</param>
    /// <returns>The configured descriptor.</returns>
    /// <exception cref="ArgumentNullException">Options are null.</exception>
    /// <exception cref="ArgumentException">The provider key, profile path or host approval preference is invalid.</exception>
    public static ModelProviderDescriptor CreateDescriptor(CodexModelProviderRuntimeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ProviderKey);
        CodexConnectionFactory.ValidateProfile(options);
        if (options.HostPermissionMode is { } mode && !CodexModelProviderRuntimeOptions.HostPermissionModes.Contains(mode, StringComparer.Ordinal))
            throw new ArgumentException("The Codex host approval preference is unsupported.", nameof(options));
        return new(new(options.ProviderKey.Trim()), options.DisplayName ?? "Codex App Server", ProviderType)
        {
            IsEnabled = options.IsEnabled, IsDefault = options.IsDefault, ModelOrder = options.SortModels ? ModelOrder.Name : ModelOrder.Provider,
            DefaultModelId = options.SingleModelId ?? options.DefaultModelId, DefaultReasoningEffort = options.DefaultReasoningEffort,
            DefaultPermissionMode = options.HostPermissionMode, PermissionModes = CodexModelProviderRuntimeOptions.HostPermissionModes,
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
        try { if (_options.ResolveLaunchAsync is null) CodexConnectionFactory.ResolveExecutable(_options.Command); }
        catch (InvalidOperationException)
        {
            return new() { ProviderId = Descriptor.ProviderId, Availability = ModelProviderAvailability.Failed,
                StatusMessage = "Codex CLI was not found. Install 0.180.0 or configure its executable.", ErrorCategory = "codex-app-server-not-found" };
        }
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
        catch (AgentProviderFailureException) when (_options.ResolveLaunchAsync is not null)
        {
            // Plugin launchers resolve the configured command or download the pinned executable lazily.
            return new() { ProviderId = Descriptor.ProviderId, Availability = ModelProviderAvailability.Failed,
                StatusMessage = "Codex could not be found or downloaded. Check the command in Settings > Providers.", ErrorCategory = "codex-app-server-not-found" };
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
                        .Where(static value => value.HasValue).Select(static value => value.GetValueOrDefault()).Distinct().ToArray(),
                    model.InputModalities is { } modalities ? new Dictionary<string, object?> { ["supportsImageInput"] = modalities.Contains(InputModality.Image) } : null));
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
