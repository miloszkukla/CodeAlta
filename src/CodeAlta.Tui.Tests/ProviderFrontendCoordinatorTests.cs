using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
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
        var row = coordinator.LoadProviderDefinitions().Single();
        Assert.AreEqual("codex", row.ProviderKey);
        Assert.AreEqual("codex-cli", row.ProviderType);
        Assert.AreEqual(enabled, row.Enabled);
        Assert.AreEqual("configured", row.Model);
        Assert.AreEqual("low", row.ReasoningEffort);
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
    public async Task NativeCodexRows_KeepPluginSettingsAndUnknownSectionsWhenSavingBuiltIns()
    {
        using var temp = TempDirectory.Create();
        var options = new CatalogOptions { GlobalRoot = temp.Path };
        File.WriteAllText(options.ConfigPath, """
            [providers.work]
            type = "codex-cli"
            native_mode = true
            display_name = "A"
            codex_home = "~/work"
            single_model_id = "gpt-5"
            models_include_regex = "^gpt-"
            [providers.work.env]
            EXAMPLE = "value"
            [providers.legacy]
            type = "codex-app-server"
            enabled = false
            [providers.managed]
            type = "codex-cli"
            [providers.future]
            type = "unknown-plugin"
            custom = "untouched"
            [providers.direct]
            type = "codex"
            display_name = "Z"
            """);
        await using var endpoints = new CodeAlta.Agent.Harness.LoopbackHarnessToolEndpoints();
        var types = new PluginModelProviderTypes(endpoints);
        var plugin = new CodeAlta.Plugin.CodexCli.CodexCliPlugin();
        types.Attach(() => plugin.GetModelProviders().ToArray());
        var service = new ModelProviderDialogService(CreateCoordinator(options, pluginTypes: types));
        var rows = service.LoadDefinitions();
        CollectionAssert.AreEqual(new[] { "work", "legacy", "direct" }, rows.Select(row => row.ProviderKey).ToArray());
        Assert.IsNull(rows[0].Model);
        Assert.IsNull(rows[0].Enabled);
        Assert.AreEqual("gpt-5", rows[0].SingleModelId);
        Assert.IsFalse(rows[1].Enabled);
        rows[2].DisplayName = "Changed";
        await service.SaveDefinitionsAsync(rows);

        var store = new CodeAltaConfigStore(options);
        Assert.AreEqual("Changed", store.LoadGlobal().Providers!["direct"].DisplayName);
        var external = store.LoadGlobalExternalProviders().ToDictionary(item => item.ProviderKey);
        var native = external["work"].Values;
        Assert.AreEqual(true, native["native_mode"]);
        Assert.AreEqual("~/work", native["codex_home"]);
        Assert.AreEqual("gpt-5", native["single_model_id"]);
        Assert.IsFalse(native.ContainsKey("enabled"));
        Assert.IsFalse(native.ContainsKey("model"));
        Assert.IsFalse(native.ContainsKey("reasoning_effort"));
        Assert.AreEqual("^gpt-", native["models_include_regex"]);
        Assert.AreEqual("value", ((IReadOnlyDictionary<string, object?>)native["env"]!)["EXAMPLE"]);
        Assert.AreEqual(false, external["legacy"].Values["enabled"]);
        StringAssert.Contains(File.ReadAllText(options.ConfigPath), "codex-app-server");
        Assert.IsFalse(external["managed"].Values.ContainsKey("native_mode"));
        Assert.AreEqual("untouched", external["future"].Values["custom"]);
        await plugin.OnDeactivatingAsync();
    }

    [TestMethod]
    [DataRow("codex-app-server", "")]
    [DataRow("codex-cli", "native_mode = true")]
    public async Task NativeCodexForm_EditsCommonSettingsAndPreservesConcurrentChanges(string type, string mode)
    {
        using var temp = TempDirectory.Create();
        var options = new CatalogOptions { GlobalRoot = temp.Path };
        var original = $$"""
            [providers.codex]
            type = "{{type}}"
            {{mode}}
            enabled = false
            display_name = "Disabled"
            model = "old"
            reasoning_effort = "high"
            command = "custom-codex"
            models_include_regex = "^gpt-"
            [providers.codex.env]
            EXAMPLE = "value"
            [providers.direct]
            type = "copilot"
            display_name = "Before"
            """;
        File.WriteAllText(options.ConfigPath, original);
        await using var endpoints = new CodeAlta.Agent.Harness.LoopbackHarnessToolEndpoints();
        var types = new PluginModelProviderTypes(endpoints);
        var plugin = new CodeAlta.Plugin.CodexCli.CodexCliPlugin();
        types.Attach(() => plugin.GetModelProviders().ToArray());
        var service = new ModelProviderDialogService(CreateCoordinator(options, pluginTypes: types));
        var items = service.LoadDefinitions().Select(ModelProviderEditorItemViewModel.FromDocument).ToArray();
        var native = items.Single(item => item.IsNativeCodex);
        native.Enabled = true;
        native.DisplayName = "Work";
        native.Model = "gpt-5";
        native.ReasoningEffort = "low";
        items.Single(item => !item.IsNativeCodex).DisplayName = "After";
        var draft = items.Select(item => item.ToDocument()).ToArray();
        await service.SaveDefinitionsAsync(draft);

        var store = new CodeAltaConfigStore(options);
        var saved = store.LoadGlobalExternalProviders().Single();
        Assert.AreEqual("codex", saved.ProviderKey);
        Assert.AreEqual(true, saved.Values["enabled"]);
        Assert.AreEqual("Work", saved.Values["display_name"]);
        Assert.AreEqual("gpt-5", saved.Values["model"]);
        Assert.AreEqual("low", saved.Values["reasoning_effort"]);
        Assert.AreEqual("custom-codex", saved.Values["command"]);
        Assert.AreEqual("^gpt-", saved.Values["models_include_regex"]);
        Assert.AreEqual("value", ((IReadOnlyDictionary<string, object?>)saved.Values["env"]!)["EXAMPLE"]);
        Assert.AreEqual("After", store.LoadGlobal().Providers!["direct"].DisplayName);
        StringAssert.Contains(File.ReadAllText(options.ConfigPath), type);

        var reloaded = service.LoadDefinitions().Select(ModelProviderEditorItemViewModel.FromDocument).ToArray();
        var changed = reloaded.Single(item => item.IsNativeCodex);
        changed.UseDefaultDisplayName = true;
        changed.UseDefaultModel = true;
        changed.UseDefaultReasoningEffort = true;
        changed.Enabled = false;
        await service.SaveDefinitionsAsync(reloaded.Select(item => item.ToDocument()).ToArray());
        var reset = store.LoadGlobalExternalProviders().Single().Values;
        Assert.AreEqual(false, reset["enabled"]);
        Assert.IsFalse(reset.ContainsKey("model"));
        Assert.IsFalse(reset.ContainsKey("reasoning_effort"));
        Assert.IsFalse(File.ReadAllText(options.ConfigPath).Contains("Work", StringComparison.Ordinal));

        var stale = service.LoadDefinitions();
        var text = service.LoadConfigurationContent();
        var concurrent = text.Replace("custom-codex", "other-codex", StringComparison.Ordinal);
        File.WriteAllText(options.ConfigPath, concurrent);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.SaveDefinitionsAsync(stale));
        Assert.AreEqual(concurrent, File.ReadAllText(options.ConfigPath));
        await plugin.OnDeactivatingAsync();
    }

    [TestMethod]
    public async Task DisabledNativeCodex_ProbesConfiguredAccountAndListsOnlyVisibleModelsWithoutSaving()
    {
        using var temp = TempDirectory.Create();
        var options = new CatalogOptions { GlobalRoot = temp.Path };
        const string content = """
            [providers.work]
            type = "codex-app-server"
            enabled = false
            command = "custom-codex"
            codex_home = "~/work"
            models_hide = ["hidden"]
            [providers.work.env]
            EXAMPLE = "value"
            """;
        File.WriteAllText(options.ConfigPath, content);
        await using var endpoints = new CodeAlta.Agent.Harness.LoopbackHarnessToolEndpoints();
        var types = new PluginModelProviderTypes(endpoints);
        var plugin = new CodeAlta.Plugin.CodexCli.CodexCliPlugin();
        var ready = true;
        var disposed = 0;
        var contribution = plugin.GetModelProviders().Single() with
        {
            CreateRuntime = context =>
            {
                Assert.IsTrue(context.Settings.IsEnabled);
                Assert.AreEqual("work", context.Settings.ProviderKey);
                Assert.AreEqual("custom-codex", context.Settings.GetString("command"));
                Assert.AreEqual("~/work", context.Settings.GetString("codex_home"));
                Assert.AreEqual("value", context.Settings.GetMap("env")["EXAMPLE"]);
                return new ProbeRuntime(context.Descriptor, ready, () => disposed++);
            },
        };
        types.Attach(() => [contribution]);
        var service = new ModelProviderDialogService(CreateCoordinator(options, pluginTypes: types));
        var row = service.LoadDefinitions().Single();
        Assert.IsFalse(row.Enabled);
        Assert.IsTrue((await service.TestProviderAsync(row)).Success);
        var models = await service.ListSelectableModelsAsync(row);
        Assert.IsTrue(models.Success);
        Assert.AreEqual("shown", models.Models.Single().Id);
        ready = false;
        var failed = await service.TestProviderAsync(row);
        Assert.IsFalse(failed.Success);
        Assert.AreEqual("Sign in first.", failed.Message);
        Assert.AreEqual(content, File.ReadAllText(options.ConfigPath));
        File.AppendAllText(options.ConfigPath, "\n# concurrent edit");
        Assert.IsFalse((await service.TestProviderAsync(row)).Success);
        Assert.AreEqual(3, disposed);
        await plugin.OnDeactivatingAsync();
    }

    private sealed class ProbeRuntime(ModelProviderDescriptor descriptor, bool ready, Action dispose) : IAgentModelProviderRuntime
    {
        public ModelProviderDescriptor Descriptor => descriptor;
        public ModelProviderRuntimeDescriptor RuntimeDescriptor => throw new NotSupportedException();
        public IModelProviderModelCatalog? ModelCatalog => null;
        public AgentRuntimeProviderRegistration CreateProviderRegistration() => throw new NotSupportedException();
        public IModelProviderTurnExecutor CreateTurnExecutor() => throw new NotSupportedException();
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<ModelProviderProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new ModelProviderProbeResult
            {
                ProviderId = descriptor.ProviderId,
                Availability = ready ? ModelProviderAvailability.Ready : ModelProviderAvailability.Failed,
                StatusMessage = ready ? "Ready" : "Sign in first.",
                Models = [new("shown"), new("hidden")],
            });
        public ValueTask DisposeAsync()
        {
            dispose();
            return ValueTask.CompletedTask;
        }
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
