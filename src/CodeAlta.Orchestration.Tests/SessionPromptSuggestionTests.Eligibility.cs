using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Orchestration.Tests;

public sealed partial class SessionPromptSuggestionTests
{
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task PlanModeBlocksSeparateRequestsEvenWhenInheritedFromTheProvider(bool inherited)
    {
        using var temp = TempDirectory.Create();
        var provider = new AnsweringProvider();
        provider.Descriptor = provider.Descriptor with
        {
            ProviderType = "claude-code", PermissionModes = ["default", "acceptEdits", "plan", "bypassPermissions"],
            DefaultPermissionMode = inherited ? "plan" : "default",
        };
        var options = new CatalogOptions { GlobalRoot = temp.GlobalRoot };
        new CodeAltaConfigStore(options).SaveGlobalPromptSuggestionMode(PromptSuggestionMode.Separate);
        await File.AppendAllTextAsync(options.ConfigPath, "\n[providers.fake-suggestions]\ntype = 'claude-code'\nenabled = true\n"
            + (inherited ? "permission_mode = 'plan'\n" : ""));
        await using var host = await CreateHostAsync(temp, provider, showsSuggestions: true);
        var session = await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Plan");
        var id = session.SessionId;
        if (inherited) Assert.AreEqual("plan", host.RuntimeService.GetNewSessionPermissionMode("fake-suggestions"));
        // The user-facing selector intentionally omits Plan. Exercise a stored mode through the runtime.
        else await host.RuntimeService.SetOwnedPermissionModeAsync(session, "plan").WithinAsync(TestDeadlines.Hang);
        await SendAsync(host, id);
        Assert.IsFalse(await host.RuntimeService.CanPredictAsync(id, "fake-suggestions", CancellationToken.None));
        Assert.IsTrue(await host.RuntimeService.DetachRuntimeSessionAsync(id).WithinAsync(TestDeadlines.Hang));
        Assert.AreEqual(inherited ? null : "plan", provider.Requests.Single().PermissionMode);
    }

    [TestMethod]
    public async Task RawProviderWithSandboxedToolsSkipsStandalonePrediction()
    {
        using var temp = TempDirectory.Create();
        var provider = new AnsweringProvider();
        var options = new CatalogOptions { GlobalRoot = temp.GlobalRoot };
        new CodeAltaConfigStore(options).SaveGlobalPromptSuggestionMode(PromptSuggestionMode.Separate);
        await File.AppendAllTextAsync(options.ConfigPath, "\n[sandbox]\nall_sessions = 'strict'\n");
        await using var host = await CreateHostAsync(temp, provider, showsSuggestions: true, sandbox: true);
        var id = (await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Sandbox")).SessionId;
        await SendAsync(host, id);
        Assert.IsTrue((await host.RuntimeService.GetSessionSandboxAsync(id)).IsSandboxed);
        Assert.IsFalse(await host.RuntimeService.CanPredictAsync(id, "fake-suggestions", CancellationToken.None));
        Assert.IsTrue(await host.RuntimeService.DetachRuntimeSessionAsync(id).WithinAsync(TestDeadlines.Hang));
        Assert.HasCount(1, provider.Requests);
    }

    [TestMethod]
    [DataRow(false, "go ahead")]
    [DataRow(true, "show the diff")]
    public async Task SeparateSuggestion_UsesTheProvidersDraftRegardlessOfWordingOrSourceLabels(bool labeled, string draft)
    {
        using var temp = TempDirectory.Create();
        var provider = new AnsweringProvider();
        var settings = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.GlobalRoot });
        settings.SaveGlobalPromptSuggestions(false);
        await using var host = await CreateHostAsync(temp, provider, showsSuggestions: true);
        var id = (await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Draft")).SessionId;
        await SendAsync(host, id);
        var run = provider.Requests.Single().RunId;
        var state = await host.SessionViewCatalog.JournalStore.CreateSessionStore().GetStateAsync(id);
        var messages = AgentSession.PredictionHistory(await host.RuntimeService.GetHistoryAsync(id), run).ToArray();
        if (labeled)
            messages[^1] = messages[^1] with { Details = JsonElement.Parse("""{"moderation":{"flagged":true}}""") };
        var input = new AgentPredictionInput(run, "fake-model", temp.ProjectRoot, state!, messages);
        settings.SaveGlobalPromptSuggestionSettings(true, PromptSuggestionMode.Separate, null);
        var strategy = new StandalonePromptPrediction(host.AgentHub, "fake-suggestions", settings.LoadGlobalPromptSuggestionSettings(), host.RuntimeService);
        provider.PredictionReply.SetResult($$"""{"suggestion":"{{draft}}"}""");
        var result = await strategy.PredictAsync(input, static () => true, CancellationToken.None).WithinAsync(TestDeadlines.Hang);
        Assert.AreEqual(draft, result.Suggestion);
        Assert.HasCount(1, provider.Requests.Where(static request => request.IsPromptPrediction));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ExplicitLocalCatchUpClaimsTheLastUnattemptedTurnOnceEvenOnAbstention(bool abstain)
    {
        using var temp = TempDirectory.Create();
        var provider = new AnsweringProvider { Reply = "Completed." };
        var options = new CatalogOptions { GlobalRoot = temp.GlobalRoot };
        await File.WriteAllTextAsync(options.ConfigPath, """
            [sessions]
            prompt_suggestions = true
            prompt_suggestion_mode = "separate"
            prompt_suggestion_sample_rate = 0.0
            prompt_suggestion_catch_up_sample_rate = 1.0
            """);
        await using var host = await CreateHostAsync(temp, provider, showsSuggestions: true);
        var session = await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Catch up");
        var id = session.SessionId;
        await SendAsync(host, id, "Check the parser. synthetic-secret-value");
        Assert.IsTrue(await host.RuntimeService.DetachRuntimeSessionAsync(id).WithinAsync(TestDeadlines.Hang));
        Assert.HasCount(1, provider.Requests);
        if (abstain)
        {
            // A previous request may finish after this turn becomes idle.
            var charge = new AgentPredictionResult(null, new AgentOperationUsageSnapshot("old-model", 5, 2));
            var store = host.SessionViewCatalog.JournalStore.CreateSessionStore();
            var summary = (await store.GetSessionSummaryAsync(id))!;
            await store.AppendEventsAsync(summary.ProtocolFamily, summary.ProviderKey, id,
                [charge.UsageEvent(summary.ProviderId, id)!], CancellationToken.None);
        }
        host.AgentHub.SecretMasker!.Retain("synthetic-secret-value");
        provider.PredictionReply.SetResult(abstain ? """{"suggestion":null}""" : """{"suggestion":"show tests"}""");
        await host.RuntimeService.CatchUpExternalTurnsAsync(id).WithinAsync(TestDeadlines.Hang);
        await host.RuntimeService.CatchUpExternalTurnsAsync(id).WithinAsync(TestDeadlines.Hang);
        var prediction = provider.Requests.Single(static request => request.IsPromptPrediction);
        var text = ((AgentMessagePart.Text)prediction.Conversation.Single().Parts.Single()).Value;
        StringAssert.Contains(text, "Check the parser.");
        Assert.IsFalse(text.Contains("synthetic-secret-value", StringComparison.Ordinal));
        var state = await ObserveAsync(host, session);
        Assert.AreEqual(abstain ? null : "show tests", state.PromptSuggestion);
        if (!abstain) Assert.AreEqual(provider.Requests.First().RunId.Value, state.PromptSuggestionRunId);
    }

    [TestMethod]
    public async Task ResumingAfterAPredictionKeepsTheForegroundUsageAndTheNextTurnsModel()
    {
        using var temp = TempDirectory.Create();
        var provider = new AnsweringProvider { ReportedModel = "fake-model" };
        provider.PredictionReply.SetResult("""{"suggestion":"show tests"}""");
        var settings = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.GlobalRoot });
        settings.SaveGlobalPromptSuggestionSettings(true, PromptSuggestionMode.Separate, "prediction-model");
        string id;
        await using (var host = await CreateHostAsync(temp, provider, showsSuggestions: true))
        {
            id = (await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Restart")).SessionId;
            var offered = FirstSuggestionAsync(host, id);
            await SendAsync(host, id);
            await offered.WithinAsync(TestDeadlines.Hang);
            Assert.IsTrue(await host.RuntimeService.DetachRuntimeSessionAsync(id).WithinAsync(TestDeadlines.Hang));
        }
        await using var reopened = await CreateHostAsync(temp, provider, showsSuggestions: true);
        var session = await reopened.RuntimeService.TryGetResumableSessionAsync(id).WithinAsync(TestDeadlines.Hang);
        await reopened.RuntimeService.EnsureCoordinatorSessionAsync(session!, Options(provider, temp)).WithinAsync(TestDeadlines.Hang);
        var store = reopened.SessionViewCatalog.JournalStore.CreateSessionStore();
        AssertForeground((await store.GetSessionSummaryAsync(id))?.Usage);
        AssertForeground((await store.GetStateAsync(id))?.Usage);
        var charges = await store.ReadUsageUpdatesAsync(id);
        var prediction = charges.Single(static update => update.Operation.Initiator == "prompt-prediction");
        Assert.AreEqual("prediction-model", prediction.Operation.Model);
        Assert.AreEqual(10L, prediction.Operation.InputTokens);
        // Release the explicit coordinator attachment before the next owned send acquires its own.
        Assert.IsTrue(await reopened.RuntimeService.DetachRuntimeSessionAsync(id).WithinAsync(TestDeadlines.Hang));
        settings.SaveGlobalPromptSuggestions(false);
        provider.ReportedModel = "next-model";
        await SendAsync(reopened, id, "Continue");
        Assert.AreEqual("fake-model", provider.Requests.Last().ModelId);
        Assert.AreEqual("next-model", (await store.GetStateAsync(id))?.Usage?.LastOperation?.Model);

        static void AssertForeground(AgentSessionUsage? usage)
        {
            Assert.AreEqual("fake-model", usage?.LastOperation?.Model);
            Assert.AreEqual(890L, usage?.LastOperation?.InputTokens);
            Assert.IsFalse(usage!.IsStandalonePrediction);
        }
    }

    [TestMethod]
    [DataRow("session-model")]
    [DataRow("override-model")]
    [DataRow("served-alias")]
    public async Task OneTurnOverrideChecksEverySourceModel(string excluded)
    {
        using var temp = TempDirectory.Create();
        var provider = new AnsweringProvider();
        var settings = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.GlobalRoot });
        settings.SaveGlobalPromptSuggestions(false);
        await using var host = await CreateHostAsync(temp, provider, showsSuggestions: true);
        var id = (await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Override")).SessionId;
        await SendAsync(host, id);
        var run = provider.Requests.Single().RunId;
        var state = await host.SessionViewCatalog.JournalStore.CreateSessionStore().GetStateAsync(id);
        var input = new AgentPredictionInput(run, "override-model", temp.ProjectRoot, state!,
            AgentSession.PredictionHistory(await host.RuntimeService.GetHistoryAsync(id), run), "session-model", "served-alias");
        settings.SaveGlobalPromptSuggestionSettings(true, PromptSuggestionMode.Separate, "prediction-model", null, null, null, [excluded]);
        var strategy = new StandalonePromptPrediction(host.AgentHub, "fake-suggestions", settings.LoadGlobalPromptSuggestionSettings(), host.RuntimeService);
        provider.PredictionReply.SetResult("""{"suggestion":"show tests"}""");
        var result = await strategy.PredictAsync(input, static () => true, CancellationToken.None).WithinAsync(TestDeadlines.Hang);
        Assert.IsNull(result.Suggestion);
        Assert.HasCount(1, provider.Requests);
    }

    [TestMethod]
    public async Task PredictionOverrideCannotBypassItsOwnSandbox()
    {
        using var temp = TempDirectory.Create();
        var provider = new AnsweringProvider();
        var options = new CatalogOptions { GlobalRoot = temp.GlobalRoot };
        await File.WriteAllTextAsync(options.ConfigPath, """
            [sessions]
            prompt_suggestion_mode = "separate"
            prompt_suggestion_model = "prediction-model"
            [providers.fake-suggestions]
            type = "openai-responses"
            enabled = true
            [providers.fake-suggestions.model_overrides."prediction-model"]
            sandbox = "strict"
            """);
        await using var host = await CreateHostAsync(temp, provider, showsSuggestions: true, sandbox: true);
        var session = await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Sandboxed target");
        var id = session.SessionId;
        await SendAsync(host, id);
        Assert.IsFalse((await host.RuntimeService.GetSessionSandboxAsync(id)).IsSandboxed);
        Assert.IsTrue((await host.RuntimeService.ResolveSandboxAsync(null, "fake-suggestions", "prediction-model", session.ProjectRef, session.SpaceId)).IsSandboxed);
        Assert.IsTrue(await host.RuntimeService.CanPredictAsync(id, "fake-suggestions", CancellationToken.None));
        Assert.IsFalse(await host.RuntimeService.CanPredictAsync(id, "fake-suggestions", CancellationToken.None, predictionModel: "prediction-model"));
        Assert.IsTrue(await host.RuntimeService.DetachRuntimeSessionAsync(id).WithinAsync(TestDeadlines.Hang));
        Assert.HasCount(1, provider.Requests);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task ReopeningAnAttachedSessionClaimsTheDeferredReplyBeforeDispatch(bool reattach, bool kept)
    {
        using var temp = TempDirectory.Create();
        var provider = kept ? new KeptProvider() : new AnsweringProvider();
        var options = new CatalogOptions { GlobalRoot = temp.GlobalRoot };
        await File.WriteAllTextAsync(options.ConfigPath, """
            [sessions]
            prompt_suggestion_mode = "separate"
            prompt_suggestion_sample_rate = 0.0
            prompt_suggestion_catch_up_sample_rate = 1.0
            """);
        await using var host = await CreateHostAsync(temp, provider, showsSuggestions: true);
        var id = (await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Open")).SessionId;
        await SendAsync(host, id);
        Assert.HasCount(1, provider.Requests);
        if (reattach)
        {
            Assert.IsTrue(await host.RuntimeService.DetachRuntimeSessionAsync(id).WithinAsync(TestDeadlines.Hang));
            var session = await host.RuntimeService.TryGetResumableSessionAsync(id).WithinAsync(TestDeadlines.Hang);
            await host.RuntimeService.EnsureCoordinatorSessionAsync(session!, Options(provider, temp)).WithinAsync(TestDeadlines.Hang);
        }
        var offered = FirstSuggestionAsync(host, id);
        await host.Commands.CatchUpExternalTurnsAsync(id).WithinAsync(TestDeadlines.Hang);
        await provider.PredictionStarted.Task.WithinAsync(TestDeadlines.Hang);
        await host.Commands.CatchUpExternalTurnsAsync(id).WithinAsync(TestDeadlines.Hang);
        provider.PredictionReply.SetResult("""{"suggestion":"show tests"}""");
        Assert.AreEqual("show tests", (await offered.WithinAsync(TestDeadlines.Hang)).Suggestion);
        Assert.IsTrue(await host.RuntimeService.DetachRuntimeSessionAsync(id).WithinAsync(TestDeadlines.Hang));
        await host.Commands.CatchUpExternalTurnsAsync(id).WithinAsync(TestDeadlines.Hang);
        Assert.HasCount(1, provider.Requests.Where(static request => request.IsPromptPrediction));
    }
}
