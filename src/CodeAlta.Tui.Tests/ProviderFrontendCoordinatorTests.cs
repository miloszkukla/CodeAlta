using CodeAlta.Agent;
using CodeAlta.Tui.App;
using CodeAlta.Tui.App.Events;
using CodeAlta.Catalog;
using CodeAlta.Hosting;
using CodeAlta.Tui.Models;
using CodeAlta.Tui.Presentation.Chat;
using CodeAlta.Tui.Threading;
using CodeAlta.Tui.ViewModels;

namespace CodeAlta.Tests;

[TestClass]
public sealed class ProviderFrontendCoordinatorTests
{
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task NativeCodexOnly_StartupCountsRegisteredProvidersAndUsesConfiguredDefaults(bool enabled)
    {
        using var temp = TempDirectory.Create();
        var options = new CatalogOptions { GlobalRoot = temp.Path };
        var content = $$"""
            [providers.codex]
            type = "codex-app-server"
            enabled = {{(enabled ? "true" : "false")}}
            model = "configured"
            reasoning_effort = "low"
            """;
        File.WriteAllText(options.ConfigPath, content);
        var store = new CodeAltaConfigStore(options);
        await using var endpoints = new CodeAlta.Agent.Harness.LoopbackHarnessToolEndpoints();
        var types = new PluginModelProviderTypes(endpoints);
        var plugin = new CodeAlta.Plugin.CodexCli.CodexCliPlugin();
        types.Attach(() => plugin.GetModelProviders().ToArray());
        await using var registry = new ModelProviderRegistry();
        var descriptors = types.RegisterOrReplace(registry, store, temp.Path, includeDisabled: false);
        var coordinator = CreateCoordinator(options, descriptors, types);

        Assert.AreEqual(enabled, coordinator.HasAnyEnabledProviders());
        Assert.AreEqual(0, coordinator.LoadProviderDefinitions().Count);
        Assert.AreEqual(enabled, coordinator.HasAnyEnabledProviders());
        var states = ModelProviderPresentation.CreateProviderStates(descriptors);
        var keys = ProviderFrontendCoordinator.EnabledProviderKeys(store.LoadGlobal(), states);
        Assert.AreEqual(enabled ? 1 : 0, keys.Count);
        if (enabled)
        {
            Assert.AreEqual("codex", keys.Single());
            var state = states["codex"];
            state.Models.Add(new AgentModelInfo("first"));
            state.Models.Add(new AgentModelInfo("configured", DefaultReasoningEffort: AgentReasoningEffort.High,
                SupportedReasoningEfforts: [AgentReasoningEffort.Low, AgentReasoningEffort.High]));
            var preferences = new ModelProviderPreferenceCoordinator(store, CodeAlta.Tui.Views.CodeAltaApp.UiLogger, registry);
            preferences.ApplyDraftModelProviderPreference(state, new SessionViewViewState(), null, null);
            Assert.AreEqual("configured", state.SelectedModelId);
            Assert.AreEqual(AgentReasoningEffort.Low, state.SelectedReasoningEffort);
        }

        Assert.AreEqual(content, File.ReadAllText(options.ConfigPath));
        await plugin.OnDeactivatingAsync();
    }

    [TestMethod]
    public void MixedProviders_SummaryCountsRegisteredPluginsAndTheirErrorsAlongsideBuiltIns()
    {
        using var temp = TempDirectory.Create();
        var options = new CatalogOptions { GlobalRoot = temp.Path };
        File.WriteAllText(options.ConfigPath, """
            [providers.codex]
            type = "codex-app-server"
            [providers.copilot]
            type = "copilot"
            [providers.disabled]
            type = "codex-cli"
            native_mode = true
            enabled = false
            [providers.future]
            type = "unknown-plugin"
            """);
        var states = ModelProviderPresentation.CreateProviderStates(
        [
            new(ModelProviderIds.Codex, "Native", "codex-cli"),
            new(ModelProviderIds.Copilot, "Copilot"),
        ]);
        var keys = ProviderFrontendCoordinator.EnabledProviderKeys(new CodeAltaConfigStore(options).LoadGlobal(), states);
        CollectionAssert.AreEquivalent(new[] { "copilot", "codex" }, keys.ToArray());

        states["copilot"].Availability = ModelProviderAvailability.Ready;
        states["codex"].Availability = ModelProviderAvailability.Failed;
        var failed = ModelProviderPresentation.BuildProviderSummaryMarkup(states.Values, isInitializing: false, configuredProviderKeys: keys);
        StringAssert.Contains(failed, "2 configured");
        StringAssert.Contains(failed, "1 error");

        states["codex"].Availability = ModelProviderAvailability.Ready;
        var ready = ModelProviderPresentation.BuildProviderSummaryMarkup(states.Values, isInitializing: false, configuredProviderKeys: keys);
        StringAssert.Contains(ready, "2 active providers");
        Assert.IsFalse(ready.Contains("1 configured", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task NativeCodexRawEditor_RejectsInvalidSettingsBeforeSaving()
    {
        using var temp = TempDirectory.Create();
        var options = new CatalogOptions { GlobalRoot = temp.Path };
        const string original = "[providers.copilot]\ntype = \"codex-app-server\"\n";
        File.WriteAllText(options.ConfigPath, original);
        await using var endpoints = new CodeAlta.Agent.Harness.LoopbackHarnessToolEndpoints();
        var types = new PluginModelProviderTypes(endpoints);
        var plugin = new CodeAlta.Plugin.CodexCli.CodexCliPlugin();
        types.Attach(() => plugin.GetModelProviders().ToArray());
        var coordinator = CreateCoordinator(options, pluginTypes: types);

        var valid = coordinator.ValidateProviderConfigurationContent(original);
        Assert.IsTrue(valid.IsValid, valid.Message);
        Assert.IsNull(valid.Warning);
        const string invalid = original + "permission_mode = \"plan\"\n";
        var result = coordinator.ValidateProviderConfigurationContent(invalid);
        Assert.IsFalse(result.IsValid);
        StringAssert.Contains(result.Message, "providers.copilot");
        StringAssert.Contains(result.Message, "permission_mode");
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => coordinator.SaveProviderConfigurationContentAsync(invalid));
        Assert.AreEqual(original, File.ReadAllText(options.ConfigPath));
        await plugin.OnDeactivatingAsync();
    }

    [TestMethod]
    [DataRow("codex", "codealta_oauth")]
    [DataRow("copilot", "github_device_flow")]
    [DataRow("xai", "xai_browser_oauth")]
    public async Task LoadProviderDefinitions_OmittedSettingsRemainDefaultInEditor(string providerType, string authSource)
    {
        using var temp = TempDirectory.Create();
        var options = new CatalogOptions { GlobalRoot = temp.Path };
        var content = $$"""
            [providers.{{providerType}}]
            type = "{{providerType}}"

            [providers.local]
            type = "llama-cpp"
            enabled = false
            server = "local/example"
            context_size = 32768
            """;
        File.WriteAllText(options.ConfigPath, content);
        var coordinator = CreateCoordinator(options);
        var service = new ModelProviderDialogService(coordinator);

        var items = service.LoadDefinitions().Select(ModelProviderEditorItemViewModel.FromDocument).ToArray();
        var item = items.Single(item => item.ProviderKey == providerType);

        Assert.IsTrue(item.UseDefaultDisplayName);
        Assert.IsTrue(item.UseDefaultModel);
        Assert.IsTrue(item.UseDefaultReasoningEffort);
        Assert.IsTrue(item.UseDefaultApiUrl);
        Assert.IsTrue(item.UseDefaultModelsDevProviderId);
        Assert.IsTrue(item.UseDefaultSingleModelId);
        Assert.IsTrue(item.UseDefaultModelsIncludeRegex);
        Assert.IsTrue(item.UseDefaultAuthSource);
        Assert.IsTrue(item.UseDefaultAccountId);
        Assert.IsTrue(item.UseDefaultModelDiscovery);
        Assert.IsTrue(item.UseDefaultResponseTransport);
        Assert.AreEqual(authSource, item.AuthSource);
        Assert.AreEqual($"{providerType}_endpoint_with_static_fallback", item.ModelDiscovery);
        Assert.IsTrue(coordinator.HasAnyEnabledProviders());
        Assert.AreEqual(content, File.ReadAllText(options.ConfigPath), "Loading the editor must not rewrite configuration.");

        item.UseDefaultModel = false;
        item.Model = "edited-model";
        var edited = item.ToDocument();
        Assert.IsNull(edited.DisplayName);
        Assert.IsNull(edited.ApiUrl);
        Assert.IsNull(edited.AuthSource);
        Assert.IsNull(edited.ModelDiscovery);
        Assert.IsNull(edited.ResponseTransport);

        var store = new CodeAltaConfigStore(options);
        var runtimeDefinition = store.LoadGlobalProviderDefinitions().Single();
        Assert.IsNotNull(runtimeDefinition.DisplayName);
        Assert.IsNotNull(runtimeDefinition.AuthSource);
        Assert.AreEqual($"{providerType}_endpoint_with_static_fallback", runtimeDefinition.ModelDiscovery);
        if (providerType == "codex")
        {
            Assert.AreEqual("https://api.openai.com/v1", runtimeDefinition.ApiUrl);
            Assert.AreEqual("http", runtimeDefinition.ResponseTransport);
        }

        await service.SaveDefinitionsAsync(items.Select(item => item.ToDocument()).ToArray());
        var saved = store.LoadGlobalConfigContent();
        Assert.IsFalse(saved.Contains("display_name", StringComparison.Ordinal));
        Assert.IsFalse(saved.Contains("api_url", StringComparison.Ordinal));
        Assert.IsFalse(saved.Contains("auth_source", StringComparison.Ordinal));
        Assert.IsFalse(saved.Contains("model_discovery", StringComparison.Ordinal));
        Assert.IsFalse(saved.Contains("response_transport", StringComparison.Ordinal));
        var reopened = service.LoadDefinitions();
        var savedProvider = reopened.Single(provider => provider.ProviderKey == providerType);
        Assert.AreEqual("edited-model", savedProvider.Model);
        Assert.IsTrue(ModelProviderEditorItemViewModel.FromDocument(savedProvider).UseDefaultModelDiscovery);
        var untouched = reopened.Single(provider => provider.ProviderKey == "local");
        Assert.AreEqual("local/example", untouched.Server);
        Assert.AreEqual(32768, untouched.ContextSize);
    }

    [TestMethod]
    public void LoadProviderDefinitions_PreservesDisabledProviderAndCustomEditorSettings()
    {
        using var temp = TempDirectory.Create();
        var options = new CatalogOptions { GlobalRoot = temp.Path };
        File.WriteAllText(options.ConfigPath, """
            [providers.codex]
            type = "codex"
            enabled = false
            display_name = " My ChatGPT "
            model = " gpt-5.4 "
            reasoning_effort = " low "
            api_url = " http://localhost:5111/v1 "
            model_discovery = " static "
            response_transport = " websocket_with_http_fallback "
            max_concurrent_requests = 2
            """);
        var coordinator = CreateCoordinator(options);

        var item = ModelProviderEditorItemViewModel.FromDocument(coordinator.LoadProviderDefinitions().Single());

        Assert.IsFalse(item.Enabled);
        Assert.IsFalse(coordinator.HasAnyEnabledProviders());
        Assert.IsFalse(item.UseDefaultDisplayName);
        Assert.IsFalse(item.UseDefaultModel);
        Assert.IsFalse(item.UseDefaultReasoningEffort);
        Assert.IsFalse(item.UseDefaultApiUrl);
        Assert.IsFalse(item.UseDefaultModelDiscovery);
        Assert.IsFalse(item.UseDefaultResponseTransport);
        Assert.IsTrue(item.UseDefaultAuthSource);
        var definition = item.ToDocument();
        Assert.AreEqual("My ChatGPT", definition.DisplayName);
        Assert.AreEqual("gpt-5.4", definition.Model);
        Assert.AreEqual("low", definition.ReasoningEffort);
        Assert.AreEqual("http://localhost:5111/v1", definition.ApiUrl);
        Assert.AreEqual("static", definition.ModelDiscovery);
        Assert.AreEqual("websocket_with_http_fallback", definition.ResponseTransport);
        Assert.AreEqual(2, definition.MaxConcurrentRequests);
    }

    [TestMethod]
    public async Task SaveDefinitions_RefusesToReplaceProvidersThatChangedSinceLoad()
    {
        using var temp = TempDirectory.Create();
        var options = new CatalogOptions { GlobalRoot = temp.Path };
        var otherWriter = new CodeAltaConfigStore(options);
        otherWriter.SaveGlobalConfigContent("""
            [providers.codex]
            type = "codex"
            """);
        var service = new ModelProviderDialogService(CreateCoordinator(options));
        var draft = service.LoadDefinitions();
        draft.Single().Model = "draft-model";

        otherWriter.UpdateGlobalProviderDefinitions(providers =>
        {
            providers.Add(new CodeAltaProviderDocument { ProviderKey = "other", ProviderType = "copilot", Enabled = false });
            return true;
        });
        var onDisk = otherWriter.LoadGlobalConfigContent();

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.SaveDefinitionsAsync(draft));
        Assert.AreEqual(onDisk, otherWriter.LoadGlobalConfigContent());

        var reloaded = service.LoadDefinitions();
        reloaded.Single(provider => provider.ProviderKey == "codex").Model = "draft-model";
        await service.SaveDefinitionsAsync(reloaded);
        var saved = otherWriter.LoadGlobal().Providers!;
        Assert.AreEqual("draft-model", saved["codex"].Model);
        Assert.IsFalse(saved["other"].Enabled);
    }

    [TestMethod]
    public void TryBuildActiveProviderTestResult_UsesReadyProviderState()
    {
        var definition = new CodeAltaProviderDocument
        {
            ProviderKey = "copilot",
            ProviderType = "copilot",
        };
        var providerState = new ModelProviderState(ModelProviderIds.Copilot, "Copilot")
        {
            Availability = ModelProviderAvailability.Ready,
            StatusMessage = "Ready",
        };
        providerState.Models.Add(new AgentModelInfo("gpt-4.1"));
        providerState.Models.Add(new AgentModelInfo("gpt-4o"));

        var reused = ProviderFrontendCoordinator.TryBuildActiveProviderTestResult(
            definition,
            new Dictionary<string, ModelProviderState>(StringComparer.OrdinalIgnoreCase)
            {
                [definition.ProviderKey] = providerState,
            },
            out var result);

        Assert.IsTrue(reused);
        Assert.IsTrue(result.Success);
        Assert.AreEqual(2, result.ModelCount);
        StringAssert.Contains(result.Message, "Using active model provider");
    }

    [TestMethod]
    public void TryBuildActiveProviderTestResult_UsesFailureStatusForProvider()
    {
        var definition = new CodeAltaProviderDocument
        {
            ProviderKey = "codex",
            ProviderType = "codex",
        };
        var providerState = new ModelProviderState(ModelProviderIds.Codex, "Codex")
        {
            Availability = ModelProviderAvailability.Failed,
            StatusMessage = "Codex startup failed.",
        };

        var reused = ProviderFrontendCoordinator.TryBuildActiveProviderTestResult(
            definition,
            new Dictionary<string, ModelProviderState>(StringComparer.OrdinalIgnoreCase)
            {
                [definition.ProviderKey] = providerState,
            },
            out var result);

        Assert.IsTrue(reused);
        Assert.IsFalse(result.Success);
        Assert.AreEqual(0, result.ModelCount);
        Assert.AreEqual("Codex startup failed.", result.Message);
    }

    [TestMethod]
    public void TryBuildActiveProviderTestResult_DoesNotReuseMissingProviderState()
    {
        var definition = new CodeAltaProviderDocument
        {
            ProviderKey = "openai",
            ProviderType = "openai-chat",
        };
        var reused = ProviderFrontendCoordinator.TryBuildActiveProviderTestResult(
            definition,
            new Dictionary<string, ModelProviderState>(StringComparer.OrdinalIgnoreCase),
            out var result);

        Assert.IsFalse(reused);
        Assert.AreEqual(default, result);
    }

    private static ProviderFrontendCoordinator CreateCoordinator(CatalogOptions options,
        IReadOnlyList<ModelProviderDescriptor>? descriptors = null, PluginModelProviderTypes? pluginTypes = null)
    {
        var states = ModelProviderPresentation.CreateProviderStates(descriptors ?? []);
        var events = new FrontendEventPublisher(new InlineUiDispatcher());
        var initialization = new ModelProviderInitializationCoordinator(
            new ModelProviderInitializationService(new ModelProviderRegistry()),
            descriptors ?? [], states, static action => action(), events);
        return new ProviderFrontendCoordinator(null, options, initialization, states,
            static action => action(), events, static (_, _, _) => { }, pluginTypes);
    }

    private sealed class InlineUiDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;

        public void Post(Action action) => action();

        public Task InvokeAsync(Action action)
        {
            action();
            return Task.CompletedTask;
        }

        public Task<T> InvokeAsync<T>(Func<T> action) => Task.FromResult(action());
    }

    private sealed class TempDirectory(string path) : IDisposable
    {
        public string Path { get; } = path;

        public static TempDirectory Create()
        {
            var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"CodeAlta.ProviderEditor.Tests.{Guid.NewGuid():N}");
            Directory.CreateDirectory(path);
            return new TempDirectory(path);
        }

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
