using CodeAlta.Agent;
using CodeAlta.Agent.Codex;
using CodeAlta.Agent.Harness;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.CodexAppServer;
using CodeAlta.Hosting;
using CodeAlta.Plugin.CodexCli;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Tests;

[TestClass]
public sealed class CodexCliNativeModeTests
{
    [TestMethod]
    public async Task LegacyProvider_LoadsAsNativeAndOnlyMigratesOnExplicitSave()
    {
        using var root = new TestProfile();
        var path = Path.Combine(root.Path, "config.toml");
        var home = Path.Combine(root.Path, "work-profile");
        var content = $$"""
            [providers.codex-app-server]
            type = "codex-app-server"
            enabled = false

            [providers.work]
            type = " Codex-App-Server "
            display_name = "My Codex"
            command = "custom-codex"
            args = []
            api_key = "  "
            request = {}
            codex_home = '{{home}}'
            single_model_id = "selected"
            models_include_regex = "^selected$"
            permission_mode = "acceptEdits"
            sort_models = true

            [providers.managed]
            type = "codex-cli"
            """;
        File.WriteAllText(path, content);
        var store = new CodeAltaConfigStore(new() { GlobalRoot = root.Path });
        var plugin = new CodexCliPlugin { UserDataDirectory = root.Path };
        await using var endpoints = new LoopbackHarnessToolEndpoints();
        var types = new PluginModelProviderTypes(endpoints);
        types.Attach(() => plugin.GetModelProviders().ToArray());
        var validation = CodeAltaConfigStore.ValidateGlobalConfigContent(content, path, type => types.Find(type) is not null);
        Assert.IsTrue(validation.IsValid, validation.Message);
        Assert.IsNull(validation.Warning);

        var byKey = store.LoadGlobalExternalProviders().ToDictionary(p => p.ProviderKey);
        var disabled = PluginModelProviderTypes.CreateSettings(byKey["codex-app-server"], null);
        Assert.IsFalse(disabled.IsEnabled);
        Assert.AreEqual("Codex App Server", disabled.DisplayName);
        Assert.IsTrue(disabled.GetBoolean("native_mode"));
        Assert.AreEqual("codex", CodexCliSettings.Read(disabled).Command);
        Assert.IsFalse(byKey["managed"].Values.ContainsKey("native_mode"));
        Assert.IsFalse(byKey["managed"].Values.ContainsKey("command"));

        var provider = byKey["work"];
        var settings = PluginModelProviderTypes.CreateSettings(provider, "work");
        Assert.AreEqual("codex-cli", settings.ProviderType);
        Assert.AreEqual("My Codex", settings.DisplayName);
        Assert.AreEqual("custom-codex", CodexCliSettings.Read(settings).Command);
        Assert.AreEqual(home, CodexCliSettings.Read(settings).ConfiguredHome);
        Assert.AreEqual("^selected$", settings.GetString("models_include_regex"));
        Assert.IsTrue(types.TryCreateProviderRegistration(settings, root.Path, out var descriptor, out var create));
        Assert.IsTrue(descriptor.IsDefault);
        Assert.AreEqual("acceptEdits", descriptor.DefaultPermissionMode);
        Assert.AreEqual("selected", descriptor.DefaultModelId);
        Assert.AreEqual("codex-app-server", descriptor.NativeSessionProtocol);
        await using var runtime = create();
        Assert.IsInstanceOfType<CodexModelProviderRuntime>(runtime);
        Assert.AreEqual(content, File.ReadAllText(path));
        Assert.IsFalse(Directory.Exists(home));

        store.SaveGlobalExternalProvider(provider.ProviderKey, provider.ProviderType, provider.Values);
        var reloaded = store.LoadGlobalExternalProviders().Single(p => p.ProviderKey == "work");
        Assert.AreEqual("codex-cli", reloaded.ProviderType);
        Assert.AreEqual(true, reloaded.Values["native_mode"]);
        Assert.AreEqual(home, reloaded.Values["codex_home"]);
        Assert.IsTrue(File.ReadAllText(path).Contains("type = \"codex-app-server\"", StringComparison.Ordinal));
        await plugin.OnDeactivatingAsync();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LegacyAndSavedNativeProviders_InheritTheCliEnvironmentForSessionsAndProbes(bool save)
    {
        using var root = new TestProfile();
        var home = Path.Combine(root.Path, "profile");
        var path = Path.Combine(root.Path, "config.toml");
        File.WriteAllText(path, $"""
            [providers.work]
            type = "codex-app-server"
            command = '{Environment.ProcessPath}'
            codex_home = '{home}'
            """);
        var store = new CodeAltaConfigStore(new() { GlobalRoot = root.Path });
        var provider = store.LoadGlobalExternalProviders().Single();
        if (save)
        {
            store.SaveGlobalExternalProvider(provider.ProviderKey, provider.ProviderType, provider.Values);
            provider = store.LoadGlobalExternalProviders().Single();
        }

        var plugin = new CodexCliPlugin { UserDataDirectory = root.Path };
        var options = plugin.CreateOptions(PluginModelProviderTypes.CreateSettings(provider, null), null, null, null);
        Assert.IsTrue(options.Settings.NativeMode);
        foreach (var directory in new[] { root.Path, null })
        {
            var process = await options.ResolveNativeLaunchAsync(directory, null, CancellationToken.None);
            Assert.AreEqual(directory ?? options.ProbeDirectory, process.WorkingDirectory);
            var environment = process.Environment!;
            Assert.AreEqual(home, environment["CODEX_HOME"]);
            Assert.IsNull(environment["CLAUDECODE"]);
            foreach (var name in new[] { "OPENAI_API_KEY", "CODEX_API_KEY", "CODEX_SQLITE_HOME" })
            {
                // A missing entry inherits the process value. Null would remove it, a copy could expose it.
                Assert.IsFalse(environment.ContainsKey(name), name);
                Assert.IsFalse(File.ReadAllText(path).Contains(name, StringComparison.Ordinal), name);
            }
        }
        await plugin.OnDeactivatingAsync();
    }

    [TestMethod]
    public async Task NativeEnvironment_ExplicitSessionAndProviderValuesTakePrecedence()
    {
        using var root = new TestProfile();
        var home = Path.Combine(root.Path, "profile");
        var database = Path.Combine(root.Path, "state");
        var settings = new PluginProviderSettings("work", "codex-cli", new Dictionary<string, object?>
        {
            ["command"] = Environment.ProcessPath, ["codex_home"] = home, ["native_mode"] = true,
            ["env"] = new Dictionary<string, object?>
            {
                ["OPENAI_API_KEY"] = "provider", ["CODEX_API_KEY"] = "provider", ["CODEX_SQLITE_HOME"] = database,
            },
        });
        Assert.IsEmpty(CodexCliSettings.Validate(settings));
        var plugin = new CodexCliPlugin { UserDataDirectory = root.Path };
        var options = plugin.CreateOptions(settings, null, null, null);
        var session = new AgentProcessEnvironment(new Dictionary<string, string> { ["CODEX_API_KEY"] = "session", ["CODEX_HOME"] = "other" });
        var launch = await options.ResolveNativeLaunchAsync(root.Path, session, CancellationToken.None);
        var probe = await options.ResolveNativeLaunchAsync(null, null, CancellationToken.None);
        Assert.AreEqual("provider", launch.Environment!["OPENAI_API_KEY"]);
        Assert.AreEqual("session", launch.Environment["CODEX_API_KEY"]);
        Assert.AreEqual("provider", probe.Environment!["CODEX_API_KEY"]);
        Assert.AreEqual(database, launch.Environment["CODEX_SQLITE_HOME"]);
        Assert.AreEqual(home, launch.Environment["CODEX_HOME"]);
        await plugin.OnDeactivatingAsync();
    }

    [TestMethod]
    public void ManagedEnvironment_StripsInheritedKeysAndDatabaseAndHonorsExplicitCredentials()
    {
        var request = new CodexCliConnectionRequest(new("codex", ["app-server"], null, false),
            "profile", new Dictionary<string, string> { ["OPENAI_API_KEY"] = "provider" }, "work", TestTime.Seconds(5));
        var environment = CodexCliProcessConnectionFactory.BuildEnvironment(request, false, ':', static _ => "inherited");
        Assert.AreEqual("provider", environment["OPENAI_API_KEY"]);
        Assert.IsNull(environment["CODEX_API_KEY"]);
        Assert.IsNull(environment["CODEX_SQLITE_HOME"]);
    }

    [TestMethod]
    [DataRow("api_key", "test-secret")]
    [DataRow("api_key_env", "API_TOKEN")]
    [DataRow("api_key_secret", "test-secret")]
    [DataRow("api_url", "https://example.invalid")]
    [DataRow("auth_source", "oauth")]
    [DataRow("account_id", "other")]
    [DataRow("args", "--example")]
    [DataRow("anthropic_api_key", "ignore")]
    [DataRow("service_tier", "priority")]
    [DataRow("models_dev_provider_id", "openai")]
    [DataRow("network_timeout_seconds", 30)]
    [DataRow("codex_home", "relative/profile")]
    [DataRow("permission_mode", "plan")]
    [DataRow("permission_mode", "AcceptEdits")]
    [DataRow("permission_mode", false)]
    [DataRow("models_include_regex", "[")]
    [DataRow("models_include_regex", false)]
    [DataRow("single_model_id", 1)]
    public void NativeMode_RejectsInvalidSettingsBeforeLaunch(string key, object value)
    {
        var settings = new PluginProviderSettings("work", "codex-cli", new Dictionary<string, object?>
        {
            ["native_mode"] = true, [key] = key == "args" ? new[] { value } : value,
        });
        var problem = CodexCliSettings.Validate(settings).Single();
        StringAssert.Contains(problem, key);
        Assert.DoesNotContain("test-secret", problem);
    }

    [TestMethod]
    public async Task NativeProbe_MissingConfiguredExecutableReportsNotFound()
    {
        using var root = new TestProfile();
        var plugin = new CodexCliPlugin { UserDataDirectory = root.Path };
        var settings = new PluginProviderSettings("work", "codex-cli", new Dictionary<string, object?>
        {
            ["command"] = Path.Combine(root.Path, "missing-codex"), ["native_mode"] = true,
        });
        var descriptor = new ModelProviderDescriptor(new("work"), "Work", "codex-cli");
        await using var endpoints = new LoopbackHarnessToolEndpoints();
        await using var runtime = plugin.GetModelProviders().Single().CreateRuntime(new(settings, descriptor, root.Path, endpoints));
        var probe = await runtime.ProbeAsync();
        Assert.AreEqual("codex-app-server-not-found", probe.ErrorCategory);
        await plugin.OnDeactivatingAsync();
    }

    [TestMethod]
    public async Task NativeMode_IsExplicitAndKeepsTheRegisteredProviderKey()
    {
        using var root = new TestProfile();
        var plugin = new CodexCliPlugin { UserDataDirectory = root.Path };
        var contribution = plugin.GetModelProviders().Single();
        Assert.IsTrue(contribution.Settings.Any(field => field.Key == "native_mode" && field.Kind == PluginProviderSettingKind.Boolean));
        foreach (var key in new[] { "single_model_id", "models_include_regex" })
        {
            Assert.IsTrue(contribution.Settings.Any(field => field.Key == key && field.Advanced && field.Kind == PluginProviderSettingKind.Text));
        }
        await using var endpoints = new LoopbackHarnessToolEndpoints();
        var descriptor = new ModelProviderDescriptor(new("work"), "Work", "codex-cli");
        foreach (var native in new[] { false, true })
        {
            var values = new Dictionary<string, object?>();
            if (native) values.Add("native_mode", true);
            var settings = new PluginProviderSettings("work", "codex-cli", values);
            Assert.AreEqual(native ? "codex-app-server" : null, contribution.NativeSessionProtocol?.Invoke(settings));
            var options = plugin.CreateOptions(settings, endpoints, null, null);
            var expectedHome = native ? Path.GetFullPath(CodexAppServerHome.NativeDefault) : CodexAppServerHome.GetDefault(root.Path, "work");
            Assert.AreEqual(expectedHome, options.Home);
            await using var runtime = contribution.CreateRuntime(new(settings, descriptor, root.Path, endpoints));
            Assert.AreSame(descriptor, runtime.Descriptor);
            Assert.AreEqual("work", runtime.RuntimeDescriptor.ProviderKey);
            Assert.AreEqual(native ? "codex-app-server" : "codex-cli", runtime.RuntimeDescriptor.ProtocolFamily);
            Assert.AreEqual(native, runtime is CodexModelProviderRuntime);
            Assert.AreEqual(native, runtime.CreateTurnExecutor() is IAgentProviderNativeSessions);
        }
        await plugin.OnDeactivatingAsync();
    }

    [TestMethod]
    public void NativeMode_AllowsAnExistingProfileOnlyWhenExplicit()
    {
        var values = new Dictionary<string, object?> { ["codex_home"] = "~/.codex" };
        var settings = new PluginProviderSettings("work", "codex-cli", values);
        Assert.IsNotEmpty(CodexCliSettings.Validate(settings));
        values["native_mode"] = "true";
        Assert.IsNotEmpty(CodexCliSettings.Validate(settings));
        values["native_mode"] = true;
        Assert.IsEmpty(CodexCliSettings.Validate(settings));
        values["env"] = new Dictionary<string, object?> { ["CODEX_HOME"] = "elsewhere" };
        Assert.IsNotEmpty(CodexCliSettings.Validate(settings));
    }

    [TestMethod]
    public async Task NativeAccountInspectionAndSignIn_PreserveUserConfiguration()
    {
        using var root = new TestProfile();
        var home = Path.Combine(root.Path, "profile");
        Directory.CreateDirectory(home);
        var config = Path.Combine(home, "config.toml");
        const string original = "sandbox_mode = \"read-only\"\n";
        File.WriteAllText(config, original);
        var server = new CodexAppServerFake { SignedIn = false };
        var plugin = new CodexCliPlugin { UserDataDirectory = root.Path, ConnectionFactory = server };
        var settings = new PluginProviderSettings("work", "codex-cli", new Dictionary<string, object?>
        {
            ["command"] = "dotnet", ["native_mode"] = true, ["codex_home"] = home,
        });
        var options = plugin.CreateOptions(settings, null, null, null);
        Assert.AreEqual(home, options.Home);
        var probe = await CodexCliInspector.InspectAsync(options, CancellationToken.None);
        Assert.IsFalse(probe.SignedIn);
        await CodexCliAccount.SignInAsync(options, true, (_, _) => ValueTask.CompletedTask, null, CancellationToken.None);
        Assert.AreEqual(original, File.ReadAllText(config));
        Assert.IsFalse(Directory.Exists(Path.Combine(home, "skills")));
        await plugin.OnDeactivatingAsync();
    }

    [TestMethod]
    public void NativeMode_CreatesOnlyTheProfileDirectoryAndRejectsManagedSettings()
    {
        using var root = new TestProfile();
        var home = Path.Combine(root.Path, "profile");
        CodexCliHomeConfig.Prepare(home, nativeMode: true);
        Assert.IsTrue(Directory.Exists(home));
        Assert.IsEmpty(Directory.GetFileSystemEntries(home));

        CodexCliHomeConfig.Prepare(home, nativeMode: false);
        Assert.ThrowsExactly<IOException>(() => CodexCliHomeConfig.Prepare(home, nativeMode: true));
        Assert.AreEqual(CodexCliHomeConfig.Content, File.ReadAllText(Path.Combine(home, "config.toml")));
    }

    [TestMethod]
    public void ManagedMode_DoesNotOverwriteAnExistingNativeProfile()
    {
        using var root = new TestProfile();
        var config = Path.Combine(root.Path, "config.toml");
        const string original = "sandbox_mode = \"read-only\"\n";
        File.WriteAllText(config, original);

        Assert.ThrowsExactly<IOException>(() => CodexCliHomeConfig.Write(root.Path));
        Assert.AreEqual(original, File.ReadAllText(config));
        Assert.IsFalse(Directory.Exists(Path.Combine(root.Path, "skills")));
    }

    [TestMethod]
    [TestCategory("CodexLive")]
    public async Task NativeProbe_UsesAnIsolatedProfileWithoutSigningInOrStartingATurn()
    {
        if (Environment.GetEnvironmentVariable("CODEALTA_TEST_CODEX_PATH") is not { Length: > 0 } command)
        {
            Assert.Inconclusive("Set CODEALTA_TEST_CODEX_PATH to test a real Codex installation.");
            return;
        }

        using var root = new TestProfile();
        var home = Directory.CreateDirectory(Path.Combine(root.Path, "profile")).FullName;
        var config = Path.Combine(home, "config.toml");
        const string original = "sandbox_mode = \"read-only\"\n";
        File.WriteAllText(config, original);
        var plugin = new CodexCliPlugin { UserDataDirectory = root.Path };
        var settings = new PluginProviderSettings("work", "codex-cli", new Dictionary<string, object?>
        {
            ["command"] = command, ["native_mode"] = true, ["codex_home"] = home,
            ["env"] = new Dictionary<string, object?> { ["OPENAI_API_KEY"] = "", ["CODEX_API_KEY"] = "", ["CODEX_SQLITE_HOME"] = home },
        });
        var descriptor = new ModelProviderDescriptor(new("work"), "Work", "codex-cli");
        await using var endpoints = new LoopbackHarnessToolEndpoints();
        await using var runtime = plugin.GetModelProviders().Single().CreateRuntime(new(settings, descriptor, root.Path, endpoints));
        var probe = await runtime.ProbeAsync();

        Assert.AreEqual("codex-app-server-signed-out", probe.ErrorCategory, probe.StatusMessage);
        Assert.IsNotEmpty(probe.Models);
        var usageProvider = ConfiguredProviderUsage.DescribePluginProvider(new("work", "codex-cli", new Dictionary<string, object?>
        {
            ["command"] = command, ["native_mode"] = true, ["codex_home"] = home,
        }));
        using var http = new HttpClient();
        var usage = await ConfiguredProviderUsage.ReadAsync(usageProvider!, root.Path, http, default);
        Assert.AreEqual(AgentSubscriptionUsageReading.ToolSignedOut, usage.Status);
        Assert.AreEqual(original, File.ReadAllText(config));
        await plugin.OnDeactivatingAsync();
    }

    private sealed class TestProfile : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("alta-native-").FullName;
        public void Dispose() => Directory.Delete(Path, true);
    }
}
