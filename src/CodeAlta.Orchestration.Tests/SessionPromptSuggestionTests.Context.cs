using System.Collections.Concurrent;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.Orchestration.Hosting;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Orchestration.Tests;

public sealed partial class SessionPromptSuggestionTests
{
    [TestMethod]
    [DataRow(false, null)]
    [DataRow(true, null)]
    [DataRow(false, "prediction-model")]
    [DataRow(true, "prediction-model")]
    public async Task PredictionTargetDoesNotInheritTheForegroundModelOverride(bool deferred, string? selected)
    {
        using var temp = TempDirectory.Create();
        var options = new CatalogOptions { GlobalRoot = temp.GlobalRoot };
        if (deferred)
            await File.WriteAllTextAsync(options.ConfigPath, """
                [sessions]
                prompt_suggestion_sample_rate = 0.0
                prompt_suggestion_catch_up_sample_rate = 1.0
                """);
        new CodeAltaConfigStore(options).SaveGlobalPromptSuggestionSettings(true, PromptSuggestionMode.Separate, selected);
        var provider = new AnsweringProvider();
        provider.PredictionReply.SetResult("""{"suggestion":"show tests"}""");
        await using var host = await CreateHostAsync(temp, provider, showsSuggestions: true);
        var session = await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Override");
        var offered = FirstSuggestionAsync(host, session.SessionId);
        await host.RuntimeService.SendAsync(session, Options(provider, temp), new AgentSendOptions
        {
            Input = AgentInput.Text("one turn"), ModelOverride = "override-model",
        }).WithinAsync(TestDeadlines.Hang);
        if (deferred)
        {
            Assert.HasCount(1, provider.Requests);
            await host.Commands.CatchUpExternalTurnsAsync(session.SessionId).WithinAsync(TestDeadlines.Hang);
        }
        await offered.WithinAsync(TestDeadlines.Hang);
        Assert.AreEqual("override-model", provider.Requests.Single(static p => !p.IsStandalone).ModelId);
        Assert.AreEqual(selected ?? "fake-model", provider.Requests.Single(static p => p.IsPromptPrediction).ModelId);
    }

    [TestMethod]
    public async Task PredictionUsageDuringDetachIsRecordedOnceBeforeJournalRelease()
    {
        using var temp = TempDirectory.Create();
        var provider = new AnsweringProvider();
        new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.GlobalRoot }).SaveGlobalPromptSuggestionMode(PromptSuggestionMode.Separate);
        await using var host = await CreateHostAsync(temp, provider, showsSuggestions: true);
        var session = await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Detach");
        var id = session.SessionId;
        var store = host.SessionViewCatalog.JournalStore.CreateSessionStore();
        await SendAsync(host, id);
        var token = await provider.PredictionStarted.Task.WithinAsync(TestDeadlines.Hang);
        Assert.IsTrue(await host.RuntimeService.DetachRuntimeSessionAsync(id).WithinAsync(TestDeadlines.Hang));
        Assert.IsTrue(token.IsCancellationRequested);
        Assert.IsNull((await store.GetSessionSummaryAsync(id))?.PromptSuggestion);
        var charge = (await store.ReadUsageUpdatesAsync(id)).Single(static u => u.Operation.Initiator == "prompt-prediction");
        Assert.AreEqual(0.01, charge.Operation.Cost);
        var resumed = await host.RuntimeService.TryGetResumableSessionAsync(id).WithinAsync(TestDeadlines.Hang);
        await host.RuntimeService.EnsureCoordinatorSessionAsync(resumed!, Options(provider, temp)).WithinAsync(TestDeadlines.Hang);
        await host.Commands.CatchUpExternalTurnsAsync(id).WithinAsync(TestDeadlines.Hang);
        Assert.IsTrue(await host.RuntimeService.DetachRuntimeSessionAsync(id).WithinAsync(TestDeadlines.Hang));
        Assert.HasCount(1, (await store.ReadUsageUpdatesAsync(id)).Where(static u => u.Operation.Initiator == "prompt-prediction"));
        Assert.HasCount(1, provider.Requests.Where(static request => request.IsPromptPrediction));
    }

    [TestMethod]
    public async Task PredictionAfterSpaceRevocationRetainsUsageWithoutPublishing()
    {
        using var temp = TempDirectory.Create();
        var options = new CatalogOptions { GlobalRoot = temp.GlobalRoot };
        var settings = new CodeAltaConfigStore(options);
        settings.SaveGlobalPromptSuggestionMode(PromptSuggestionMode.Separate);
        var provider = new AnsweringProvider();
        var key = provider.Descriptor.ProviderId.Value;
        await File.AppendAllTextAsync(options.ConfigPath, $"\n[providers.{key}]\ntype = 'claude-code'\nenabled = true\n");
        await using var host = await CreateHostAsync(temp, provider, showsSuggestions: true);
        var session = await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Space");
        var offered = FirstSuggestionAsync(host, session.SessionId);
        await SendAsync(host, session.SessionId);
        await provider.PredictionStarted.Task.WithinAsync(TestDeadlines.Hang);
        settings.SaveGlobalSpaceAssignment(SpaceResourceKind.Provider, key, ["business"]);
        provider.PredictionReply.SetResult("""{"suggestion":"stale"}""");
        var store = host.SessionViewCatalog.JournalStore.CreateSessionStore();
        using var deadline = new CancellationTokenSource(TestDeadlines.Hang);
        while (!(await store.ReadUsageUpdatesAsync(session.SessionId)).Any(static u => u.Operation.Initiator == "prompt-prediction"))
            await Task.Delay(10, deadline.Token);
        Assert.IsTrue(await host.RuntimeService.DetachRuntimeSessionAsync(session.SessionId).WithinAsync(TestDeadlines.Hang));
        Assert.IsFalse(offered.IsCompleted);
        Assert.IsNull((await store.GetSessionSummaryAsync(session.SessionId))?.PromptSuggestion);
    }

    [TestMethod]
    public async Task CodexThreadPredictionUsesTheAttachedExecutorWithoutCopyingTheTranscript()
    {
        using var temp = TempDirectory.Create();
        var settings = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.GlobalRoot });
        settings.SaveGlobalPromptSuggestionSettings(true, PromptSuggestionMode.CodexThread, null, "low", null, null, null);
        var providers = new ConcurrentQueue<SamplingProvider>();
        var descriptor = new SamplingProvider().Descriptor;
        await using var host = await CodeAltaHost.CreateAsync(new CodeAltaHostOptions
        {
            GlobalRoot = temp.GlobalRoot, CurrentProjectPath = temp.ProjectRoot, IsHeadless = true,
            AutoApproveOwnedPermissions = true, OwnedCommandReceiptCapacity = 32, ShowsPromptSuggestions = true,
            ConfigureModelProviders = registry => registry.RegisterOrReplace(descriptor, () =>
            {
                var provider = new SamplingProvider();
                providers.Enqueue(provider);
                return provider;
            }),
        }, CancellationToken.None);
        var id = (await host.Commands.CreateDraftSessionAsync(host.CurrentProject, descriptor, "Native")).SessionId;
        var offered = FirstSuggestionAsync(host, id);
        await SendAsync(host, id, "source-marker");
        Assert.AreEqual("run tests", (await offered.WithinAsync(TestDeadlines.Hang)).Suggestion);
        var owner = providers.Single(static p => !p.Requests.IsEmpty);
        Assert.IsTrue(owner.Requests.Single().EnableThreadSampling);
        Assert.AreSame(owner, providers.Single(static p => p.Sample is not null));
        var (state, instructions, model, effort) = owner.Sample!.Value;
        Assert.AreEqual(id, state.SessionId);
        Assert.AreEqual("fake-model", model);
        Assert.AreEqual(AgentReasoningEffort.Low, effort);
        Assert.IsFalse(instructions.Contains("source-marker", StringComparison.Ordinal));
        Assert.IsFalse(instructions.Contains(owner.Reply, StringComparison.Ordinal));
        Assert.IsTrue(await host.RuntimeService.DetachRuntimeSessionAsync(id).WithinAsync(TestDeadlines.Hang));
        var store = host.SessionViewCatalog.JournalStore.CreateSessionStore();
        Assert.HasCount(1, (await store.ReadUsageUpdatesAsync(id)).Where(static u => u.Operation.Initiator == "prompt-prediction"));
    }

    [TestMethod]
    public void CodexThreadPredictionSkipsAHistoryThatWouldRequireRedaction()
    {
        var old = new AgentRunId("old");
        var latest = new AgentRunId("latest");
        var now = DateTimeOffset.UtcNow;
        var user = new AgentContentCompletedEvent(ModelProviderIds.OpenAIResponses, "session", now, old,
            AgentContentKind.User, "input", null, "private", null) { IsUntrustedRelay = true };
        var answer = user with { Kind = AgentContentKind.Assistant, IsUntrustedRelay = false };
        var idle = new AgentSessionUpdateEvent(user.ProviderId, "session", now, old, AgentSessionUpdateKind.Idle, null);
        AgentEvent[] history =
        [
            user, answer, idle,
            user with { RunId = latest, IsUntrustedRelay = false, Content = "local" },
            answer with { RunId = latest, Content = "done" }, idle with { RunId = latest },
        ];
        Assert.HasCount(2, AgentSession.PredictionHistory(history, latest));
        Assert.IsEmpty(AgentSession.PredictionHistory(history, latest, usesProviderThread: true));
        history[0] = user with { IsUntrustedRelay = false };
        Assert.HasCount(4, AgentSession.PredictionHistory(history, latest, usesProviderThread: true));
    }

    [TestMethod]
    public async Task CodexThreadPredictionNeverFallsBackToASeparateRequest()
    {
        using var temp = TempDirectory.Create();
        var provider = new AnsweringProvider();
        new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.GlobalRoot }).SaveGlobalPromptSuggestionMode(PromptSuggestionMode.CodexThread);
        await using var host = await CreateHostAsync(temp, provider, showsSuggestions: true);
        var id = (await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Unsupported")).SessionId;
        await SendAsync(host, id);
        Assert.IsTrue(await host.RuntimeService.DetachRuntimeSessionAsync(id).WithinAsync(TestDeadlines.Hang));
        Assert.HasCount(1, provider.Requests);
        Assert.IsFalse(provider.Requests.Single().IsStandalone);
    }

    private sealed class SamplingProvider : AnsweringProvider, IAgentProviderThreadSampling
    {
        public (AgentSessionState State, string Instructions, string? Model, AgentReasoningEffort? Effort)? Sample { get; private set; }
        public bool Available { get; set; } = true;
        public bool CanSampleThread(AgentSessionState state, bool allowWebSearch) => Available;

        public Task<AgentTurnResponse> SampleThreadAsync(AgentSessionState state, string instructions, string? modelId,
            AgentReasoningEffort? effort, bool allowWebSearch, CancellationToken cancellationToken)
        {
            Sample = (state, instructions, modelId, effort);
            return Task.FromResult(ScriptedTurnProvider.Answer("""{"suggestion":"run tests"}"""));
        }
    }
}
