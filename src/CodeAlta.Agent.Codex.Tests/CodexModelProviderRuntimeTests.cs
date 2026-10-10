using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Agent.Runtime;

namespace CodeAlta.Agent.Codex.Tests;

[TestClass]
public sealed class CodexModelProviderRuntimeTests
{
    [TestMethod]
    [DataRow("default")]
    [DataRow("acceptEdits")]
    [DataRow("bypassPermissions")]
    public async Task HostApprovalPreference_IsDescribedWithoutOverridingNativeSandboxOrApprovalSettings(string preference)
    {
        await using var factory = new ScriptedCodexFactory();
        var options = factory.CreateOptions(hostPermissionMode: preference);
        var descriptor = CodexModelProviderRuntime.CreateDescriptor(options);
        Assert.AreEqual(0, factory.Connections.Count);
        Assert.AreEqual(preference, descriptor.DefaultPermissionMode);
        CollectionAssert.AreEqual(new[] { "default", "acceptEdits", "bypassPermissions" }, descriptor.PermissionModes!.ToArray());
        await using var runtime = new CodexModelProviderRuntime(options);
        await CodexTurnExecutorTests.ExecuteAsync((CodexTurnExecutor)runtime.CreateTurnExecutor(), CodexTurnExecutorTests.Request([CodexTurnExecutorTests.User("native owns its policy")]));

        var server = factory.Connections.Single();
        foreach (var method in new[] { "thread/start", "turn/start" })
        {
            var request = server.Requests(method).Single().GetProperty("params");
            foreach (var field in new[] { "approvalPolicy", "sandbox", "sandboxPolicy", "baseInstructions", "permissions" })
                Assert.IsFalse(request.TryGetProperty(field, out _), "Host approval preference unexpectedly replaced native " + field);
        }
        Assert.AreEqual(AgentTransportKind.CodexAppServer, runtime.RuntimeDescriptor.TransportKind);
        Assert.IsTrue(factory.ProcessOptions.Single().EnableMultiAgentV2);
    }

    [TestMethod]
    public void HostApprovalModes_AreImmutableAndUnsupportedPreferencesFailBeforeConnecting()
    {
        var modes = (IList<string>)CodexModelProviderRuntimeOptions.HostPermissionModes;
        Assert.IsTrue(modes.IsReadOnly);
        Assert.ThrowsExactly<NotSupportedException>(() => modes[0] = "plan");
        CollectionAssert.AreEqual(new[] { "default", "acceptEdits", "bypassPermissions" }, modes.ToArray());
        foreach (var mode in new[] { "plan", "auto", "dontAsk", "AcceptEdits" })
            Assert.ThrowsExactly<ArgumentException>(() => CodexModelProviderRuntime.CreateDescriptor(new() { ProviderKey = "native", HostPermissionMode = mode }));
    }

    [TestMethod]
    public async Task ModelAndAccountInspection_UseSeparateOwnedConnectionsInTheConfiguredProfileWithoutHarnessOverrides()
    {
        await using var factory = new ScriptedCodexFactory();
        var profile = Path.Combine(Path.GetTempPath(), "CodeAlta-native-model-profile-" + Guid.NewGuid().ToString("N"));
        await using var runtime = new CodexModelProviderRuntime(factory.CreateOptions(codexHome: profile));

        await runtime.ListModelsAsync(runtime.RuntimeDescriptor);
        var probe = await runtime.ProbeAsync();

        Assert.AreEqual(ModelProviderAvailability.Ready, probe.Availability);
        Assert.AreEqual(2, factory.Connections.Count);
        CollectionAssert.AreEqual(new[] { "model/list" }, factory.Connections[0].Frames.Select(frame => frame.GetProperty("method").GetString()!).ToArray());
        CollectionAssert.AreEqual(new[] { "account/read", "model/list" }, factory.Connections[1].Frames.Select(frame => frame.GetProperty("method").GetString()!).ToArray());
        foreach (var options in factory.ProcessOptions)
        {
            Assert.AreEqual(profile, options.CodexHome);
            Assert.AreEqual(Path.GetFullPath(Environment.ProcessPath!), options.ExecutablePath);
            Assert.IsNull(options.WorkingDirectory);
            Assert.IsFalse(options.EnableMultiAgentV2);
        }
        foreach (var server in factory.Connections) await Assert.ThrowsAsync<IOException>(() => server.Client.AccountReadAsync(new()));
        Assert.IsFalse(Directory.Exists(profile));
    }

    [TestMethod]
    public async Task RuntimeConstructionAndLifecycle_AreLazyAndDisableLocalCompaction()
    {
        await using var factory = new ScriptedCodexFactory();
        await using var runtime = new CodexModelProviderRuntime(factory.CreateOptions());

        await runtime.StartAsync();
        await runtime.StopAsync();

        Assert.AreEqual(0, factory.Connections.Count);
        Assert.AreEqual("codex-app-server", runtime.Descriptor.ProviderType);
        Assert.AreEqual("codex-server", runtime.Descriptor.ProviderId.Value);
        Assert.AreEqual(AgentTransportKind.CodexAppServer, runtime.RuntimeDescriptor.TransportKind);
        Assert.IsNotNull(runtime.RuntimeDescriptor.Compaction);
        Assert.IsNotNull(runtime.RuntimeDescriptor.Profile);
        Assert.IsFalse(runtime.RuntimeDescriptor.Compaction.Enabled);
        Assert.IsTrue(runtime.RuntimeDescriptor.Profile.SupportsReasoningEffort);
        Assert.IsTrue(runtime.RuntimeDescriptor.Profile.SupportsToolResultImages);
        Assert.AreSame(runtime.CreateTurnExecutor(), runtime.CreateProviderRegistration().TurnExecutor);
    }

    [TestMethod]
    public async Task DisabledProbe_ReturnsDisabledWithoutConnecting()
    {
        await using var factory = new ScriptedCodexFactory();
        await using var runtime = new CodexModelProviderRuntime(factory.CreateOptions(enabled: false));

        var probe = await runtime.ProbeAsync();

        Assert.AreEqual(ModelProviderAvailability.Disabled, probe.Availability);
        Assert.AreEqual(0, factory.Connections.Count);
    }

    [TestMethod]
    [DataRow(false, false, ModelProviderAvailability.Ready)]
    [DataRow(true, true, ModelProviderAvailability.Ready)]
    [DataRow(true, false, ModelProviderAvailability.Failed)]
    public async Task AccountAndModelProbe_DoesNotStartCodingTurns(bool requiresAuth, bool hasAccount, ModelProviderAvailability availability)
    {
        await using var factory = new ScriptedCodexFactory { Configure = server => { server.RequiresOpenaiAuth = requiresAuth; server.HasAccount = hasAccount; } };
        await using var runtime = new CodexModelProviderRuntime(factory.CreateOptions());

        var probe = await runtime.ProbeAsync();

        Assert.AreEqual(availability, probe.Availability);
        Assert.AreEqual("test-model", probe.Models.Single().Id);
        Assert.AreEqual(AgentReasoningEffort.High, probe.Models.Single().DefaultReasoningEffort);
        Assert.AreEqual("test-model", probe.SelectedModelId);
        CollectionAssert.AreEqual(new[] { "account/read", "model/list" }, factory.Connections[0].Frames.Select(frame => frame.GetProperty("method").GetString()!).ToArray());
        Assert.AreEqual(requiresAuth && !hasAccount ? "codex-app-server-signed-out" : null, probe.ErrorCategory);
        await Assert.ThrowsAsync<IOException>(() => factory.Connections[0].Client.AccountReadAsync(new()));
    }

    [TestMethod]
    public async Task ModelCatalog_ReadsEveryPageAndFiltersHiddenAndExcludedModels()
    {
        await using var factory = new ScriptedCodexFactory
        {
            Configure = server => server.OnRequest = async (fake, frame) =>
            {
                if (frame.GetProperty("method").GetString() != "model/list") return false;
                var nextPage = frame.GetProperty("params").TryGetProperty("cursor", out _);
                await fake.ReplyAsync(frame, new JsonObject
                {
                    ["data"] = nextPage ? new JsonArray(ScriptedCodexServer.Model("include-second"), ScriptedCodexServer.Model("include-hidden", true))
                        : new JsonArray(ScriptedCodexServer.Model("include-first"), ScriptedCodexServer.Model("exclude-first")),
                    ["nextCursor"] = nextPage ? null : "page-two",
                });
                return true;
            },
        };
        await using var runtime = new CodexModelProviderRuntime(factory.CreateOptions(include: "^include-"));

        var models = await runtime.ListModelsAsync(runtime.RuntimeDescriptor);

        CollectionAssert.AreEqual(new[] { "include-first", "include-second" }, models.Select(model => model.Id).ToArray());
        Assert.AreEqual("Display include-first", models[0].DisplayName);
        Assert.AreEqual("Scripted model", models[0].Description);
        Assert.AreEqual("codex-app-server", models[0].Provider);
        var requests = factory.Connections[0].Requests("model/list");
        Assert.AreEqual(2, requests.Length);
        Assert.AreEqual(100, requests[0].GetProperty("params").GetProperty("limit").GetInt32());
        Assert.AreEqual("page-two", requests[1].GetProperty("params").GetProperty("cursor").GetString());
        Assert.AreEqual(0, factory.Connections[0].Requests("thread/start").Length);
        Assert.AreEqual(0, factory.Connections[0].Requests("turn/start").Length);
    }

    [TestMethod]
    public async Task SingleModel_ExcludesOtherCatalogEntries()
    {
        await using var factory = new ScriptedCodexFactory();
        await using var runtime = new CodexModelProviderRuntime(factory.CreateOptions(single: "other-model"));

        var models = await runtime.ListModelsAsync(runtime.RuntimeDescriptor);

        Assert.AreEqual(0, models.Count);
        Assert.AreEqual("other-model", runtime.Descriptor.DefaultModelId);
    }

    [TestMethod]
    public async Task RepeatedModelCursor_FailsWithoutStartingCodingTurns()
    {
        await using var factory = new ScriptedCodexFactory
        {
            Configure = server => server.OnRequest = async (fake, frame) =>
            {
                if (frame.GetProperty("method").GetString() != "model/list") return false;
                await fake.ReplyAsync(frame, new JsonObject { ["data"] = new JsonArray(), ["nextCursor"] = "same-cursor" });
                return true;
            },
        };
        await using var runtime = new CodexModelProviderRuntime(factory.CreateOptions());

        var error = await Assert.ThrowsExactlyAsync<IOException>(() => runtime.ListModelsAsync(runtime.RuntimeDescriptor));

        StringAssert.Contains(error.Message, "repeated model cursor");
        Assert.AreEqual(2, factory.Connections[0].Requests("model/list").Length);
        Assert.AreEqual(0, factory.Connections[0].Requests("turn/start").Length);
    }

    [TestMethod]
    public async Task ProbeFailure_UsesSafeDiagnosticsAndRetiresItsConnection()
    {
        await using var factory = new ScriptedCodexFactory
        {
            Configure = server => server.OnRequest = async (fake, frame) =>
            {
                if (frame.GetProperty("method").GetString() != "account/read") return false;
                await fake.ErrorAsync(frame, -32000, "synthetic-token-that-must-stay-private");
                return true;
            },
        };
        await using var runtime = new CodexModelProviderRuntime(factory.CreateOptions());

        var probe = await runtime.ProbeAsync();

        Assert.AreEqual(ModelProviderAvailability.Failed, probe.Availability);
        Assert.AreEqual("codex-app-server-unavailable", probe.ErrorCategory);
        Assert.IsFalse(probe.StatusMessage!.Contains("synthetic-token", StringComparison.Ordinal));
        Assert.AreEqual(0, factory.Connections[0].Requests("turn/start").Length);
        await Assert.ThrowsAsync<IOException>(() => factory.Connections[0].Client.AccountReadAsync(new()));
    }

    [TestMethod]
    public async Task ConnectionOptions_KeepExplicitProfileAndWorkingDirectory()
    {
        await using var factory = new ScriptedCodexFactory();
        var profile = Path.Combine(Path.GetTempPath(), "scripted-codex-profile");
        await using var executor = new CodexTurnExecutor(factory.CreateOptions(codexHome: profile));

        await CodexTurnExecutorTests.ExecuteAsync(executor, CodexTurnExecutorTests.Request([CodexTurnExecutorTests.User("one")]));

        var options = factory.ProcessOptions.Single();
        Assert.AreEqual(profile, options.CodexHome);
        Assert.AreEqual(Path.GetTempPath(), options.WorkingDirectory);
        Assert.AreEqual(Path.GetFullPath(Environment.ProcessPath!), options.ExecutablePath);
    }

    [TestMethod]
    public void InvalidRuntimeOptions_AreRejectedBeforeConnecting()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => new CodexModelProviderRuntime(null!));
        Assert.ThrowsExactly<ArgumentException>(() => new CodexModelProviderRuntime(new() { ProviderKey = " " }));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new CodexModelProviderRuntime(new() { ProviderKey = "provider", ControlTimeout = TimeSpan.Zero }));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new CodexModelProviderRuntime(new() { ProviderKey = "provider", ControlTimeout = TimeSpan.FromTicks(-1) }));
    }
}
