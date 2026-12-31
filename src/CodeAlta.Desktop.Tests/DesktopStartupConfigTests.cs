using CodeAlta.Agent;
using CodeAlta.Catalog;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Hosting;

namespace CodeAlta.Desktop.Tests;

[TestClass]
public sealed class DesktopStartupConfigTests
{
    private const string Broken = "[providers.codex]\nenabled = true\nreasoning_effort = high\n";
    private const string Repaired = "[providers.codex]\nenabled = true\nreasoning_effort = \"high\"\n";

    [TestMethod]
    public void BrokenConfiguration_IsRepairedInPlaceBeforeTheApplicationStarts()
    {
        using var profile = new Profile(Broken);
        var recovery = profile.Recovery();
        Assert.IsFalse(recovery.IsReady);
        int continued = 0, left = 0;
        var service = new StartupConfigService(recovery) { Continue = () => continued++, Exit = () => left++ };

        var document = service.Read(new());
        Assert.AreEqual("ok", document.Status);
        Assert.AreEqual(profile.ConfigPath, document.Path);
        Assert.AreEqual(Broken, document.Content);
        Assert.IsFalse(document.Validation!.Valid);
        Assert.AreEqual(3, document.Validation.Line);
        Assert.IsNotNull(document.Validation.Message);

        // Text is checked without being written, and text that is still wrong is not saved.
        Assert.IsTrue(service.Validate(new(Repaired)).Valid);
        Assert.IsFalse(service.Validate(new(null)).Valid);
        var refused = service.Save(new(Broken));
        Assert.AreEqual("invalid", refused.Status);
        Assert.AreEqual(3, refused.Validation!.Line);
        Assert.AreEqual("too_large", service.Save(new(new string('#', StartupConfigService.MaximumContentLength + 1))).Status);
        Assert.AreEqual(Broken, File.ReadAllText(profile.ConfigPath));
        Assert.AreEqual(0, continued);

        Assert.AreEqual("ok", service.Save(new(Repaired)).Status);
        Assert.AreEqual(Repaired, File.ReadAllText(profile.ConfigPath));
        Assert.IsTrue(recovery.IsReady);
        // The application starts once, whatever the window still sends.
        Assert.AreEqual("ok", service.Save(new(Repaired)).Status);
        Assert.AreEqual("ok", service.Leave(new()).Status);
        Assert.AreEqual(1, continued);
        Assert.AreEqual(0, left);
    }

    [TestMethod]
    public void ConfigurationChangedOnDisk_IsNotOverwritten_AndReloadShowsIt()
    {
        using var profile = new Profile(Broken);
        var continued = 0;
        var service = new StartupConfigService(profile.Recovery()) { Continue = () => continued++ };

        // Another editor repaired the file while this one was open.
        const string elsewhere = "[providers.codex]\nenabled = false\n";
        File.WriteAllText(profile.ConfigPath, elsewhere);
        var save = service.Save(new(Repaired));
        Assert.AreEqual("failed", save.Status);
        Assert.IsNotNull(save.Failure);
        Assert.AreEqual(elsewhere, File.ReadAllText(profile.ConfigPath));
        Assert.AreEqual(0, continued);

        var reloaded = service.Reload(new());
        Assert.AreEqual(elsewhere, reloaded.Content);
        Assert.IsTrue(reloaded.Validation!.Valid);
        Assert.IsNull(reloaded.Failure);
        Assert.AreEqual("ok", service.Save(new(elsewhere)).Status);
        Assert.AreEqual(1, continued);
    }

    [TestMethod]
    public void LeavingWithoutRepair_ClosesOnceAndWritesNothing()
    {
        using var profile = new Profile(Broken);
        int continued = 0, left = 0;
        var service = new StartupConfigService(profile.Recovery()) { Continue = () => continued++, Exit = () => left++ };

        Assert.AreEqual("ok", service.Leave(new()).Status);
        Assert.AreEqual("ok", service.Leave(new()).Status);
        Assert.AreEqual("ok", service.Save(new(Repaired)).Status); // Too late: the window is closing.
        Assert.AreEqual(1, left);
        Assert.AreEqual(0, continued);
        Assert.AreEqual(Broken, File.ReadAllText(profile.ConfigPath));
    }

    [TestMethod]
    public void FirstStart_CreatesTheConfiguration_AndAsksForAProvider()
    {
        using var profile = new Profile(null);
        var recovery = profile.Recovery();
        Assert.IsTrue(recovery.IsReady);
        Assert.IsTrue(File.Exists(profile.ConfigPath));
        // The default configuration lists providers and enables none.
        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = profile.Root });
        Assert.IsTrue(DesktopApplication.NeedsProviderSetup(store));

        File.WriteAllText(profile.ConfigPath, "[providers.codex]\nenabled = false\ntype = \"codex\"\n\n[providers.anthropic]\nenabled = true\ntype = \"anthropic\"\n");
        Assert.IsFalse(DesktopApplication.NeedsProviderSetup(store));
        File.WriteAllText(profile.ConfigPath, "[providers.codex]\nenabled = false\ntype = \"codex\"\n");
        Assert.IsTrue(DesktopApplication.NeedsProviderSetup(store));
        // A file that cannot be loaded is the recovery screen's business, not a provider question.
        File.WriteAllText(profile.ConfigPath, Broken);
        Assert.IsFalse(DesktopApplication.NeedsProviderSetup(store));
    }

    [TestMethod]
    [DataRow("codex-app-server", "")]
    [DataRow("codex-cli", "native_mode = true")]
    public async Task NativeCodex_RecognizesSetupBeforeProbingAndKeepsSettingsAndSessionDefaultsAligned(string type, string mode)
    {
        using var profile = new Profile(null);
        var native = $$"""
            [providers.work]
            type = "{{type}}"
            {{mode}}
            command = '{{Path.Combine(profile.Root, "missing-codex")}}'
            display_name = "A"
            models_include_regex = "^gpt-"
            """;
        File.WriteAllText(profile.ConfigPath, native);
        var options = new CatalogOptions { GlobalRoot = profile.Root };
        var store = new CodeAltaConfigStore(options);
        await using var endpoints = new CodeAlta.Agent.Harness.LoopbackHarnessToolEndpoints();
        var types = new PluginModelProviderTypes(endpoints);
        var plugin = new CodeAlta.Plugin.CodexCli.CodexCliPlugin { UserDataDirectory = profile.Root };
        types.Attach(() => plugin.GetModelProviders().ToArray());
        await using var registry = new ModelProviderRegistry();
        Assert.IsTrue(DesktopApplication.NeedsProviderSetup(store, registry));
        ConfiguredModelProviderRegistryBuilder.RegisterConfiguredProviders(registry, store, profile.Root, null, types);
        Assert.IsFalse(DesktopApplication.NeedsProviderSetup(store, registry));
        var provider = await registry.GetOrCreateRuntimeAsync(new("work"));
        Assert.AreEqual(ModelProviderAvailability.Failed, (await provider.ProbeAsync()).Availability);
        Assert.IsFalse(DesktopApplication.NeedsProviderSetup(store, registry));

        File.WriteAllText(profile.ConfigPath, native + "\n[providers.direct]\ntype = \"codex\"\ndisplay_name = \"Z\"\n");
        ConfiguredModelProviderRegistryBuilder.RegisterConfiguredProviders(registry, store, profile.Root, null, types);
        var settings = new GlobalConfigService(store, registry, profile.Root, "epoch") { PluginProviderTypes = types };
        var providers = registry.ListProviders();
        Assert.AreEqual("work", settings.Providers(new("epoch")).StartingProvider);
        Assert.AreEqual("work", new DesktopDefaultProvider(options).Of(providers)?.ProviderId.Value);
        Assert.AreEqual("direct", DesktopDefaultProvider.Pick(providers, "direct")?.ProviderId.Value);

        File.WriteAllText(profile.ConfigPath, native + "\nenabled = false\n[providers.future]\ntype = \"unknown-plugin\"\n");
        await using var disabled = new ModelProviderRegistry();
        types.RegisterOrReplace(disabled, store, profile.Root, includeDisabled: true);
        Assert.IsTrue(DesktopApplication.NeedsProviderSetup(store, disabled));
        await plugin.OnDeactivatingAsync();
    }

    [TestMethod]
    [DataRow(false, true, null, "managed")]
    [DataRow(true, true, null, "managed")]
    [DataRow(true, true, "NaTiVe", "native")]
    [DataRow(true, false, null, "direct")]
    [DataRow(true, false, "NaTiVe", "direct")]
    [DataRow(true, false, "MaNaGeD", "managed")]
    [DataRow(false, false, "native", "managed")]
    public async Task NativeCodex_MixedPluginDefaultsMatchSettingsAndSessionSelection(
        bool includeBuiltIn, bool nativeEnabled, string? configured, string expected)
    {
        using var profile = new Profile("""
            [providers.managed]
            type = "codex-cli"
            display_name = "A"
            [providers.native]
            type = "codex-cli"
            native_mode = true
            display_name = "Z"
            """);
        if (!nativeEnabled) File.AppendAllText(profile.ConfigPath, "\nenabled = false\n");
        if (includeBuiltIn) File.AppendAllText(profile.ConfigPath, "\n[providers.direct]\ntype = \"codex\"\ndisplay_name = \"B\"\n");
        if (configured is not null) File.AppendAllText(profile.ConfigPath, $"\n[chat]\ndefault_provider = \"{configured}\"\n");
        var options = new CatalogOptions { GlobalRoot = profile.Root };
        var store = new CodeAltaConfigStore(options);
        await using var endpoints = new CodeAlta.Agent.Harness.LoopbackHarnessToolEndpoints();
        var types = new PluginModelProviderTypes(endpoints);
        var plugin = new CodeAlta.Plugin.CodexCli.CodexCliPlugin { UserDataDirectory = profile.Root };
        types.Attach(() => plugin.GetModelProviders().ToArray());
        await using var registry = new ModelProviderRegistry();
        ConfiguredModelProviderRegistryBuilder.RegisterConfiguredProviders(registry, store, profile.Root, null, types);
        var settings = new GlobalConfigService(store, registry, profile.Root, "epoch") { PluginProviderTypes = types };
        var providers = registry.ListProviders();
        Assert.AreEqual(expected, settings.Providers(new("epoch")).StartingProvider);
        Assert.AreEqual(expected, new DesktopDefaultProvider(options).Of(providers)?.ProviderId.Value);
        await plugin.OnDeactivatingAsync();
    }

    [TestMethod]
    public void MixedDefault_DoesNotPromoteManagedOrUnrelatedPluginProviders()
    {
        ModelProviderDescriptor[] providers =
        [
            new(new("managed"), "A", "codex-cli"),
            new(new("other"), "B", "other") { NativeSessionProtocol = "other-protocol" },
            new(new("direct"), "Z", "codex") { IsDefault = true },
        ];
        Assert.AreEqual("direct", DesktopDefaultProvider.Pick(providers, null)?.ProviderId.Value);
        Assert.AreEqual("managed", DesktopDefaultProvider.Pick(providers, "managed")?.ProviderId.Value);
    }

    [TestMethod]
    public void BootStatus_TellsThePageWhatTheWindowIsFor()
    {
        var recovery = new BootService(developer: true).Status(new());
        Assert.AreEqual("config-recovery", recovery.State);
        Assert.IsTrue(recovery.ConfigRecovery);
        Assert.IsFalse(recovery.HostAvailable);
        Assert.IsNull(recovery.HostEpoch);
        Assert.IsTrue(recovery.DeveloperMode);
        Assert.IsFalse(recovery.ProviderSetup);

        var first = new BootService("epoch") { ProviderSetup = true }.Status(new());
        Assert.IsTrue(first.ProviderSetup);
        Assert.IsFalse(first.ConfigRecovery);
        Assert.IsTrue(first.HostAvailable);
        Assert.IsFalse(new BootService("epoch").Status(new()).ProviderSetup);
    }

    private sealed class Profile : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "codealta-startup-config-" + Guid.NewGuid().ToString("N"));

        public Profile(string? config)
        {
            Directory.CreateDirectory(_root);
            if (config is not null) File.WriteAllText(ConfigPath, config);
        }

        public string Root => _root;

        public string ConfigPath => Path.Combine(_root, "config.toml");

        public ConfigRecoveryService Recovery()
        {
            var recovery = new ConfigRecoveryService(_root, new TextFileCodec());
            recovery.Reload();
            return recovery;
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
