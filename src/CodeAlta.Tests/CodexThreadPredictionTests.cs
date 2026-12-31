using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using CodeAlta.Agent;
using CodeAlta.Agent.Harness;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.Orchestration.Hosting;
using CodeAlta.Orchestration.Runtime;
using CodeAlta.Plugin.CodexCli;

namespace CodeAlta.Tests;

[TestClass]
public sealed class CodexThreadPredictionTests
{
    private static readonly TimeSpan Deadline = TestTime.Seconds(20);

    [TestMethod]
    [DataRow(null, null, "gpt-test")]
    [DataRow(null, "gpt-mini", "gpt-mini")]
    [DataRow("gpt-test", null, "gpt-test")]
    [DataRow("gpt-test", "gpt-mini", "gpt-mini")]
    public async Task CodexThread_ResolvesTheSessionAndPredictionModelsOnTheAttachedProvider(
        string? configured, string? prediction, string expected)
    {
        using var temp = TestTempDirectory.Create();
        await using var tools = new LoopbackHarnessToolEndpoints();
        var fixture = new Fixture(temp, tools, configured);
        fixture.Configure(prediction, allowWebSearch: true);
        await using var host = await fixture.OpenAsync();
        var session = await host.Commands.CreateDraftSessionAsync(host.CurrentProject, fixture.Provider, "Models");
        var offered = FirstSuggestionAsync(host, session.SessionId);
        await host.RuntimeService.SendAsync(session, fixture.Options, new AgentSendOptions { Input = AgentInput.Text("one") }).WithinAsync(Deadline);
        Assert.AreEqual("run tests", await offered.WithinAsync(Deadline));
        var server = fixture.Server;
        Assert.AreEqual(configured, server.RequestsOf("turn/start").Single()!["model"]?.GetValue<string>());
        Assert.AreEqual(expected, server.RequestsOf("thread/sample").Single()!["model"]!.GetValue<string>());
        Assert.AreEqual("live", server.RequestsOf("thread/start").Single()!["config"]!["web_search"]!.GetValue<string>());
        if (configured is null)
        {
            Assert.HasCount(1, server.Connections, "The prediction never starts a model probe process.");
            Assert.HasCount(prediction is null ? 0 : 1, server.RequestsOf("model/list"));
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task CodexThread_ValidatesEarlierPromptsOnTheSameThreadAfterReattachment(bool untrustedRelay)
    {
        using var temp = TestTempDirectory.Create();
        await using var tools = new LoopbackHarnessToolEndpoints();
        var fixture = new Fixture(temp, tools, "gpt-test");
        fixture.Configure(null, allowWebSearch: true);
        // Only the second turn should request a prediction in the clean control.
        var settings = new CodeAltaConfigStore(fixture.Catalog);
        settings.SaveGlobalPromptSuggestions(false);
        await using var host = await fixture.OpenAsync();
        var runtime = host.RuntimeService;
        var session = await host.Commands.CreateDraftSessionAsync(host.CurrentProject, fixture.Provider, "Resume");
        var id = session.SessionId;
        await runtime.SendAsync(session, fixture.Options, new AgentSendOptions
        {
            Input = AgentInput.Text("first marker"), IsRelayed = untrustedRelay,
        }).WithinAsync(Deadline);
        Assert.IsTrue(await runtime.DetachRuntimeSessionAsync(id).WithinAsync(Deadline));

        settings.SaveGlobalPromptSuggestions(true);
        var resumed = await runtime.TryGetResumableSessionAsync(id).WithinAsync(Deadline);
        Assert.IsNotNull(resumed);
        var offered = FirstSuggestionAsync(host, id);
        fixture.Server.OnSample = _ => Task.FromResult(Answer("turn-2"));
        var run = await runtime.SendAsync(resumed, fixture.Options, new AgentSendOptions { Input = AgentInput.Text("local prompt") })
            .WithinAsync(Deadline);
        if (!untrustedRelay) Assert.AreEqual("run tests", await offered.WithinAsync(Deadline));
        await runtime.WhenSettledAsync(id).WithinAsync(Deadline);
        var history = await runtime.GetHistoryAsync(id).WithinAsync(Deadline);
        Assert.AreEqual(untrustedRelay, history.OfType<AgentContentCompletedEvent>().Single(e => e.Content == "first marker").IsUntrustedRelay);
        Assert.AreEqual(untrustedRelay ? 0 : 4, AgentSession.PredictionHistory(history, run, usesProviderThread: true).Count);
        var state = await host.SessionViewCatalog.JournalStore.CreateSessionStore().GetStateAsync(id);
        Assert.IsNotNull(state);
        Assert.IsTrue(fixture.Samplers.Any(sampler => sampler.CanSampleThread(state, allowWebSearch: true)),
            "A compatible, consented connection must remain available for both cases.");
        Assert.IsTrue(await runtime.DetachRuntimeSessionAsync(id).WithinAsync(Deadline));
        Assert.HasCount(1, fixture.Server.RequestsOf("thread/start"));
        Assert.AreEqual("thread-1", fixture.Server.RequestsOf("thread/resume").Single()!["threadId"]!.GetValue<string>());
        CollectionAssert.AreEqual(new[] { "turn-1", "turn-2" }, fixture.Server.Threads["thread-1"]);
        Assert.HasCount(untrustedRelay ? 0 : 1, fixture.Server.RequestsOf("thread/sample"));
    }

    [TestMethod]
    public async Task CodexThread_SkipsUnconfirmedModelsAndRechecksConsentAfterDiscovery()
    {
        using var temp = TestTempDirectory.Create();
        await using var tools = new LoopbackHarnessToolEndpoints();
        var fixture = new Fixture(temp, tools, null);
        // Keep the foreground connection eligible but drive predictions explicitly to await each skipped request.
        await File.WriteAllTextAsync(fixture.Catalog.ConfigPath, "[sessions]\nprompt_suggestion_sample_rate = 0.0\n");
        fixture.Configure(null, allowWebSearch: false);
        await using var host = await fixture.OpenAsync();
        var session = await host.Commands.CreateDraftSessionAsync(host.CurrentProject, fixture.Provider, "Restrictions");
        var run = await host.RuntimeService.SendAsync(session, fixture.Options, new AgentSendOptions { Input = AgentInput.Text("one") })
            .WithinAsync(Deadline);
        var state = await host.SessionViewCatalog.JournalStore.CreateSessionStore().GetStateAsync(session.SessionId);
        Assert.IsNotNull(state);
        var sampler = fixture.Samplers.Single(item => item.CanSampleThread(state, allowWebSearch: true));
        var history = await host.RuntimeService.GetHistoryAsync(session.SessionId);
        var source = new AgentPredictionInput(run, null, fixture.Options.WorkingDirectory, state,
            AgentSession.PredictionHistory(history, run, usesProviderThread: true), ReportedModel: state.Usage?.LastOperation?.Model)
        {
            ThreadSampler = sampler,
        };
        Assert.AreEqual("gpt-test", source.ReportedModel);

        async Task<string?> PredictAsync(AgentPredictionInput input, Func<bool>? stillCurrent = null)
        {
            var settings = new CodeAltaConfigStore(fixture.Catalog).LoadGlobalPromptSuggestionSettings();
            var strategy = new StandalonePromptPrediction(host.AgentHub, fixture.Provider.ProviderId.Value, settings, host.RuntimeService);
            return (await strategy.PredictAsync(input, stillCurrent ?? (() => true), CancellationToken.None).WithinAsync(Deadline)).Suggestion;
        }

        Assert.IsNull(await PredictAsync(source), "No consent to inherit the active thread's web search.");
        fixture.Configure("gpt-mini", allowWebSearch: true, excluded: ["gpt-test"]);
        Assert.IsNull(await PredictAsync(source), "The provider-confirmed source model is excluded.");
        fixture.Configure(null, allowWebSearch: true);
        Assert.IsNull(await PredictAsync(source with { Model = "one-turn", ReportedModel = "one-turn" }));
        Assert.IsEmpty(fixture.Server.RequestsOf("model/list"));

        fixture.Configure("gpt-mini", allowWebSearch: true);
        Assert.IsNull(await PredictAsync(source, () => !fixture.Server.RequestsOf("model/list").Any()),
            "Consent was revoked during model discovery.");
        Assert.HasCount(1, fixture.Server.RequestsOf("model/list"));
        fixture.Configure("gpt-unknown", allowWebSearch: true);
        Assert.IsNull(await PredictAsync(source));
        Assert.IsEmpty(fixture.Server.RequestsOf("thread/sample"));
        fixture.Configure("gpt-mini", allowWebSearch: true);
        Assert.AreEqual("run tests", await PredictAsync(source));
        Assert.HasCount(1, fixture.Server.RequestsOf("thread/sample"));
        Assert.HasCount(1, fixture.Server.Connections);
        Assert.HasCount(1, fixture.Server.RequestsOf("model/list"));
    }

    private static Task<string> FirstSuggestionAsync(CodeAltaHost host, string sessionId)
    {
        var offered = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.RuntimeService.RunEventObserver += envelope =>
        {
            if (envelope.SessionId == sessionId && envelope.Event is AgentPromptSuggestionEvent suggestion)
                offered.TrySetResult(suggestion.Suggestion);
        };
        return offered.Task;
    }

    private static JsonObject Answer(string turnId) => new()
    {
        ["sourceTurnId"] = turnId, ["responseId"] = "sample-1", ["text"] = """{"suggestion":"run tests"}""",
        ["inputTokens"] = 31, ["cachedInputTokens"] = 15, ["outputTokens"] = 4,
    };

    private sealed class Fixture(TestTempDirectory temp, LoopbackHarnessToolEndpoints tools, string? configured)
    {
        private readonly string _project = Directory.CreateDirectory(Path.Combine(temp.Path, "project")).FullName;
        internal CatalogOptions Catalog { get; } = new() { GlobalRoot = Directory.CreateDirectory(Path.Combine(temp.Path, "global")).FullName };
        internal ModelProviderDescriptor Provider { get; } = new(new ModelProviderId("codex-fake"), "Codex", "codex-cli") { DefaultModelId = configured };
        internal ConcurrentQueue<IAgentProviderThreadSampling> Samplers { get; } = new();
        internal CodexAppServerFake Server { get; } = new()
        {
            OnSample = _ => Task.FromResult(Answer("turn-1")),
        };

        internal SessionExecutionOptions Options => new()
        {
            ProviderId = Provider.ProviderId,
            ProviderKey = Provider.ProviderId.Value,
            WorkingDirectory = _project,
            ProjectRoots = [_project],
            Model = Provider.DefaultModelId,
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        };

        internal void Configure(string? model, bool allowWebSearch, IReadOnlyList<string>? excluded = null)
            => new CodeAltaConfigStore(Catalog).SaveGlobalPromptSuggestionSettings(true, PromptSuggestionMode.CodexThread,
                model ?? "", null, null, null, excluded ?? [], allowWebSearch);

        internal Task<CodeAltaHost> OpenAsync() => CodeAltaHost.CreateAsync(new CodeAltaHostOptions
        {
            GlobalRoot = Catalog.GlobalRoot,
            CurrentProjectPath = _project,
            IsHeadless = true,
            StartPlugins = false,
            ShowsPromptSuggestions = true,
            AutoApproveOwnedPermissions = true,
            OwnedCommandReceiptCapacity = 32,
            ConfigureModelProviders = registry => registry.RegisterOrReplace(Provider, () =>
            {
                var runtime = new CodexCliModelProviderRuntime(Provider, new CodexCliRuntimeOptions
                {
                    ProviderKey = Provider.ProviderId.Value,
                    ProviderName = Provider.DisplayName,
                    Settings = new CodexCliSettings("dotnet", null, new Dictionary<string, string>()),
                    Home = Path.Combine(Catalog.GlobalRoot, "codex-home"),
                    ProbeDirectory = Path.Combine(Catalog.GlobalRoot, "probe"),
                    ToolEndpoints = tools,
                    ConnectionFactory = Server,
                });
                Samplers.Enqueue((IAgentProviderThreadSampling)runtime.CreateTurnExecutor());
                return runtime;
            }),
        }, CancellationToken.None);
    }
}
