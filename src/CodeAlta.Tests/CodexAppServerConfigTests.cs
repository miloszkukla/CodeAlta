using CodeAlta.Catalog;

namespace CodeAlta.Tests;

[TestClass]
public sealed class CodexAppServerConfigTests
{
    [TestMethod]
    public void NativeProvider_RoundTripsItsProfileModelsAndHostPreferenceWithoutChangingExistingProviderKeys()
    {
        using var temp = new TempDirectory();
        var home = Path.Combine(temp.Path, "isolated-native-profile");
        var command = Path.Combine(temp.Path, "owned-codex");
        File.WriteAllText(Path.Combine(temp.Path, "config.toml"), $$"""
            [providers.codex]
            type = "codex"
            enabled = false

            [providers.openai]
            type = "openai-responses"
            enabled = false

            [providers.claude-code]
            type = "claude-code"
            enabled = false

            [providers.native]
            type = " Codex-App-Server "
            enabled = false
            command = ' {{command}} '
            codex_home = ' {{home}} '
            model = " fallback-model "
            single_model_id = " selected-model "
            models_include_regex = " ^selected- "
            reasoning_effort = "high"
            permission_mode = " acceptEdits "
            sort_models = true
            """);
        var store = new CodeAltaConfigStore(new() { GlobalRoot = temp.Path });
        var definitions = store.LoadGlobalProviderDefinitions(includeDisabled: true);
        var native = definitions.Single(item => item.ProviderKey == "native");

        Assert.AreEqual("codex-app-server", native.ProviderType);
        Assert.AreEqual("Codex App Server", native.DisplayName);
        Assert.AreEqual(command, native.Command);
        Assert.AreEqual(home, native.CodexHome);
        Assert.AreEqual("fallback-model", native.Model);
        Assert.AreEqual("selected-model", native.SingleModelId);
        Assert.AreEqual("^selected-", native.ModelsIncludeRegex);
        Assert.AreEqual("high", native.ReasoningEffort);
        Assert.AreEqual("acceptEdits", native.PermissionMode);
        Assert.AreEqual(true, native.SortModels);
        Assert.IsNull(native.ApiKey);
        Assert.IsNull(native.ApiKeyEnv);
        Assert.IsNull(native.ApiUrl);
        store.SaveGlobalProviderDefinitions(definitions);
        var reloaded = store.LoadGlobalProviderDefinitions(includeDisabled: true).ToDictionary(item => item.ProviderKey);
        Assert.AreEqual("codex", reloaded["codex"].ProviderType);
        Assert.AreEqual("openai-responses", reloaded["openai"].ProviderType);
        Assert.AreEqual("claude-code", reloaded["claude-code"].ProviderType);
        Assert.AreEqual("codex-app-server", reloaded["native"].ProviderType);
        var again = reloaded["native"];
        Assert.AreEqual((command, home, "selected-model", "^selected-", "acceptEdits"), (again.Command, again.CodexHome, again.SingleModelId, again.ModelsIncludeRegex, again.PermissionMode));
        Assert.AreEqual(false, again.Enabled);
        Assert.AreEqual("high", again.ReasoningEffort);
        Assert.AreEqual(true, again.SortModels);
        var saved = File.ReadAllText(Path.Combine(temp.Path, "config.toml"));
        StringAssert.Contains(saved, "codex_home");
        Assert.IsFalse(saved.Contains("api_key =", StringComparison.Ordinal));
        Assert.IsFalse(Directory.Exists(home), "Loading and saving a profile reference must not create or authenticate that profile.");
    }

    [TestMethod]
    public void BuiltInNativeProvider_IsDisabledAndKeepsTheSubscriptionProviderDistinct()
    {
        using var temp = new TempDirectory();
        var template = CodeAltaConfigStore.GetDefaultGlobalConfigContent();
        File.WriteAllText(Path.Combine(temp.Path, "config.toml"), template);
        var store = new CodeAltaConfigStore(new() { GlobalRoot = temp.Path });
        var definitions = store.LoadGlobalProviderDefinitions(includeDisabled: true).ToDictionary(item => item.ProviderKey);

        Assert.AreEqual(false, definitions["codex-app-server"].Enabled);
        Assert.AreEqual("codex-app-server", definitions["codex-app-server"].ProviderType);
        Assert.AreEqual("Codex App Server", definitions["codex-app-server"].DisplayName);
        Assert.AreEqual("codex", definitions["codex"].ProviderType);
        Assert.IsFalse(store.LoadGlobalProviderDefinitions().Any(item => item.ProviderKey == "codex-app-server"));
        Assert.IsNull(definitions["codex-app-server"].CodexHome);
        Assert.IsNull(definitions["codex-app-server"].ApiKey);
        Assert.AreEqual(template, File.ReadAllText(Path.Combine(temp.Path, "config.toml")));
    }

    [TestMethod]
    [DataRow("api_key = \"synthetic-secret\"", "api_key")]
    [DataRow("api_key_env = \"SYNTHETIC_API_KEY\"", "api_key_env")]
    [DataRow("api_url = \"https://provider.invalid\"", "api_url")]
    [DataRow("auth_source = \"oauth\"", "auth_source")]
    [DataRow("account_id = \"other-account\"", "account_id")]
    [DataRow("args = [\"--permission-mode\", \"bypassPermissions\"]", "args")]
    [DataRow("anthropic_api_key = \"ignore\"", "anthropic_api_key")]
    [DataRow("service_tier = \"priority\"", "service_tier")]
    [DataRow("models_dev_provider_id = \"openai\"", "models_dev_provider_id")]
    [DataRow("network_timeout_seconds = 30", "network_timeout_seconds")]
    [DataRow("codex_home = \"relative/profile\"", "codex_home")]
    [DataRow("codex_home = \"~/.codex\"", "codex_home")]
    [DataRow("permission_mode = \"plan\"", "permission_mode")]
    [DataRow("permission_mode = \"auto\"", "permission_mode")]
    [DataRow("permission_mode = \"dontAsk\"", "permission_mode")]
    [DataRow("permission_mode = \"AcceptEdits\"", "permission_mode")]
    [DataRow("models_include_regex = \"[\"", "models_include_regex")]
    public void NativeProvider_RejectsCredentialsForeignCliSettingsAndInvalidProfiles(string setting, string field)
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "config.toml");
        var content = "[providers.native]\ntype = \"codex-app-server\"\n" + setting + "\n";
        File.WriteAllText(path, content);
        var store = new CodeAltaConfigStore(new() { GlobalRoot = temp.Path });

        var failure = Assert.ThrowsExactly<InvalidDataException>(() => store.LoadGlobalProviderDefinitions(includeDisabled: true));

        StringAssert.Contains(failure.InnerException?.Message, field);
        Assert.AreEqual(content, File.ReadAllText(path));
    }

    [TestMethod]
    [DataRow("codex")]
    [DataRow("openai-responses")]
    [DataRow("anthropic")]
    [DataRow("claude-code")]
    public void ExistingProviders_RejectTheNativeProfileField(string providerType)
    {
        using var temp = new TempDirectory();
        File.WriteAllText(Path.Combine(temp.Path, "config.toml"), $$"""
            [providers.existing]
            type = "{{providerType}}"
            enabled = false
            codex_home = '{{Path.Combine(temp.Path, "profile")}}'
            """);
        var store = new CodeAltaConfigStore(new() { GlobalRoot = temp.Path });

        var failure = Assert.ThrowsExactly<InvalidDataException>(() => store.LoadGlobalProviderDefinitions(includeDisabled: true));

        StringAssert.Contains(failure.InnerException?.Message, "codex_home");
    }

    private sealed class TempDirectory : IDisposable
    {
        internal string Path { get; } = Directory.CreateTempSubdirectory("CodeAlta-native-config-").FullName;
        public void Dispose() => Directory.Delete(Path, true);
    }
}
