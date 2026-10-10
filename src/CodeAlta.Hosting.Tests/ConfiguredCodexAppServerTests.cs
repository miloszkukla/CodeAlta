using CodeAlta.Agent;
using CodeAlta.Agent.Codex;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;

namespace CodeAlta.Hosting.Tests;

[TestClass]
public sealed class ConfiguredCodexAppServerTests
{
    [TestMethod]
    [DataRow("default")]
    [DataRow("acceptEdits")]
    [DataRow("bypassPermissions")]
    public async Task NativeRegistration_IsLazyAndPreservesItsHostApprovalPreference(string preference)
    {
        var root = Path.Combine(Path.GetTempPath(), "CodeAlta-native-registration-" + Guid.NewGuid().ToString("N"));
        var definition = new CodeAltaProviderDocument
        {
            ProviderKey = "native-cli", ProviderType = "codex-app-server", DisplayName = " Native fixture ", Enabled = false,
            Command = " /missing/fixture-codex ", CodexHome = Path.Combine(root, "native-profile"), PermissionMode = " " + preference + " ",
            Model = " fallback-model ", SingleModelId = " selected-model ", ModelsIncludeRegex = " ^selected- ", ReasoningEffort = "high", SortModels = true,
        };

        Assert.IsTrue(ConfiguredModelProviderRegistryBuilder.TryCreateProviderRegistration(definition, root, null, out var descriptor, out var factory));
        Assert.AreEqual("native-cli", descriptor.ProviderId.Value);
        Assert.AreEqual("codex-app-server", descriptor.ProviderType);
        Assert.AreEqual("Native fixture", descriptor.DisplayName);
        Assert.AreEqual("selected-model", descriptor.DefaultModelId);
        Assert.AreEqual(AgentReasoningEffort.High, descriptor.DefaultReasoningEffort);
        Assert.AreEqual(preference, descriptor.DefaultPermissionMode);
        CollectionAssert.AreEqual(new[] { "default", "acceptEdits", "bypassPermissions" }, descriptor.PermissionModes!.ToArray());
        Assert.IsFalse(descriptor.IsEnabled);
        Assert.IsTrue(descriptor.SortModels);
        Assert.IsNull(descriptor.BaseUri);
        await using var runtime = factory();
        Assert.IsInstanceOfType<CodexModelProviderRuntime>(runtime);
        await runtime.StartAsync();
        await runtime.StopAsync();
        Assert.AreEqual(descriptor, runtime.Descriptor);
        var native = (IAgentModelProviderRuntime)runtime;
        Assert.AreEqual(AgentTransportKind.CodexAppServer, native.RuntimeDescriptor.TransportKind);
        Assert.AreEqual(preference, native.RuntimeDescriptor.Profile!.PermissionModes.Single(mode => mode == preference));
        Assert.IsFalse(native.RuntimeDescriptor.Compaction!.Enabled);
        Assert.IsFalse(Directory.Exists(root), "Descriptor creation and runtime lifecycle must not create a profile or start the missing executable.");
    }

    [TestMethod]
    public async Task NativeAndSubscriptionRegistrations_PreserveDistinctExistingKeysAndMeanings()
    {
        await using var registry = new ModelProviderRegistry();
        var root = Path.Combine(Path.GetTempPath(), "CodeAlta-native-keys-" + Guid.NewGuid().ToString("N"));
        var descriptors = ConfiguredModelProviderRegistryBuilder.RegisterOrReplaceConfiguredProviders(registry,
            [new() { ProviderKey = "codex", ProviderType = "codex", Enabled = false },
                new() { ProviderKey = "openai", ProviderType = "openai-responses", Enabled = false, ApiKey = "synthetic-test-key" },
                new() { ProviderKey = "claude-code", ProviderType = "claude-code", Enabled = false },
                new() { ProviderKey = "codex-app-server", ProviderType = "codex-app-server", Enabled = false }], root);

        CollectionAssert.AreEqual(new[] { "codex", "openai", "claude-code", "codex-app-server" }, descriptors.Select(item => item.ProviderId.Value).ToArray());
        CollectionAssert.AreEqual(new[] { "codex", "openai-responses", "claude-code", "codex-app-server" }, descriptors.Select(item => item.ProviderType).ToArray());
        Assert.AreEqual(4, registry.ListProviders(includeDisabled: true).Count);
        Assert.AreEqual(0, registry.ListProviders().Count);
        Assert.IsFalse(Directory.Exists(root));
        Assert.IsTrue(ConfiguredProviderUsage.Supports("codex-app-server"));
        Assert.IsTrue(ConfiguredProviderUsage.Supports("codex"));
        CollectionAssert.AreEqual(new[] { "default", "acceptEdits", "bypassPermissions" }, ConfiguredModelProviderRegistryBuilder.GetPermissionModes(" Codex-App-Server ").ToArray());
        Assert.AreEqual(0, ConfiguredModelProviderRegistryBuilder.GetPermissionModes("codex").Count);
    }
}
