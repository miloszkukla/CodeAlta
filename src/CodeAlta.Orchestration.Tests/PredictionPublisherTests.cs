using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.Orchestration.Hosting;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Orchestration.Tests;

[TestClass]
public sealed class PredictionPublisherTests
{
    [TestMethod]
    public void PredictionUsageCountsTowardsTotalsButNeverRestoresTheSessionWindow()
    {
        var provider = new ModelProviderId("test");
        var now = DateTimeOffset.UtcNow;
        var main = new AgentSessionUsage(new AgentWindowUsageSnapshot(120, 4000, 2),
            new AgentOperationUsageSnapshot("main", 100, 20) { IsTemporaryOverride = true },
            UpdatedAt: now, PromptCacheExpiresAt: now.AddMinutes(5));
        var prediction = new AgentPredictionResult(null, new AgentOperationUsageSnapshot("other", 50, 5, Cost: 0.1, CostUnit: "USD"));
        AgentEvent[] history =
        [
            new AgentSessionUpdateEvent(provider, "session", now, new AgentRunId("run"), AgentSessionUpdateKind.UsageUpdated, null, Usage: main),
            prediction.UsageEvent(provider, "session")!,
        ];
        Assert.AreEqual(main, AgentUsageFactory.RecoverUsageFromHistory(history));
        Assert.IsNull(AgentUsageFactory.RecoverUsageFromHistory(history, skipDurableEvents: 1));
        var outcome = SessionOutcome.From(history, isRunning: false);
        Assert.AreEqual(main, outcome.FinalUsage);
        Assert.AreEqual(2, outcome.Usage.OperationCount);
        Assert.AreEqual(175L, outcome.Usage.TotalTokens);
        Assert.AreEqual(0.1, outcome.Usage.Cost);
        Assert.IsNull(SessionOutcome.From([history[1]], isRunning: false).FinalUsage);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DisabledOrSupersededPredictionRecordsItsUsageOnceWithoutPublishing(bool supersede)
    {
        await using var root = new HeadlessTestRoot();
        var provider = new Provider(root.GlobalRoot);
        await using var host = await CreateHostAsync(root, provider);
        var config = new CodeAltaConfigStore(host.CatalogOptions);
        config.SaveGlobalPromptSuggestionMode(PromptSuggestionMode.Separate);
        var id = (await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Usage")).SessionId;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<AgentTurnResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.Predict = (_, _) => { started.TrySetResult(); return answer.Task; };
        try
        {
            await SendAsync(host, id);
            await started.Task.WithinAsync(TestDeadlines.Hang);
            config.SaveGlobalPromptSuggestions(false);
            if (supersede) await SendAsync(host, id);
        }
        finally { answer.TrySetResult(ScriptedTurnProvider.Answer("""{"suggestion":"too late"}""")); }

        var store = host.SessionViewCatalog.JournalStore.CreateSessionStore();
        using var deadline = new CancellationTokenSource(TestDeadlines.Hang);
        while (!(await store.ReadUsageUpdatesAsync(id)).Any(static update => update.Operation.Initiator == "prompt-prediction"))
            await Task.Delay(10, deadline.Token);
        Assert.IsTrue(await host.RuntimeService.DetachRuntimeSessionAsync(id).WithinAsync(TestDeadlines.Hang));
        var summary = await store.GetSessionSummaryAsync(id);
        Assert.IsNotNull(summary);
        Assert.IsNull(summary.PromptSuggestion);
        Assert.HasCount(1, (await store.ReadUsageUpdatesAsync(id)).Where(static update => update.Operation.Initiator == "prompt-prediction"));
    }

    [TestMethod]
    public async Task ProviderSelectionClearsAnAlreadySavedSuggestion()
    {
        await using var root = new HeadlessTestRoot();
        var provider = new Provider(root.GlobalRoot);
        await using var host = await CreateHostAsync(root, provider);
        var id = (await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Transfer")).SessionId;
        await SendAsync(host, id);
        var store = host.SessionViewCatalog.JournalStore.CreateSessionStore();
        var original = await store.GetSessionSummaryAsync(id);
        Assert.IsNotNull(original);
        var run = host.RuntimeService.LastRunIdOf(id);
        Assert.IsNotNull(run);
        await provider.Publisher!.PublishAsync(run.Value,
            () => store.UpsertSessionAsync(original with { PromptSuggestion = "old", PromptSuggestionRunId = run }), CancellationToken.None);
        Assert.AreEqual("old", (await store.GetSessionSummaryAsync(id))?.PromptSuggestion);
        var before = await host.RuntimeService.ReadProviderSelectionAsync(id);
        Assert.IsNotNull(before);
        Assert.AreEqual("ok", await host.RuntimeService.SelectOwnedProviderAsync(before, "target").WithinAsync(TestDeadlines.Hang));
        var after = await store.GetSessionSummaryAsync(id);
        Assert.IsNotNull(after);
        Assert.AreEqual("target", after.ProviderKey);
        Assert.IsNull(after.PromptSuggestion);
        Assert.IsNull(after.PromptSuggestionRunId);
    }

    [TestMethod]
    public async Task PredictionFinishingDuringProviderSelection_CannotOverwriteTheNewProvider()
    {
        await using var root = new HeadlessTestRoot();
        var provider = new Provider(root.GlobalRoot);
        await using var host = await CreateHostAsync(root, provider);
        var session = await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Switch");
        var id = session.SessionId;
        await SendAsync(host, id);
        var runtime = host.RuntimeService;
        var before = await runtime.ReadProviderSelectionAsync(id);
        Assert.IsNotNull(before);
        var store = host.SessionViewCatalog.JournalStore.CreateSessionStore();
        var original = await store.GetSessionSummaryAsync(id);
        Assert.IsNotNull(original);
        var run = runtime.LastRunIdOf(id);
        Assert.IsNotNull(run);
        var publisher = provider.Publisher;
        Assert.IsNotNull(publisher);

        // Submit the completion while the switch holds the actor. A result from the old attachment must wait for
        // the decision and be discarded after it commits, even if cancellation has not reached the provider yet.
        Task? publication = null;
        var switched = await runtime.SelectOwnedProviderAsync(before, "target", carryOver: null, authorize: (_, _, _, _) =>
        {
            publication = publisher.PublishAsync(run.Value,
                () => store.UpsertSessionAsync(original with { PromptSuggestion = "stale" }), CancellationToken.None);
            Assert.IsFalse(publication.IsCompleted, "The prediction must enter the session mailbox.");
            return ValueTask.FromResult<(string?, string?)>((null, null));
        }).WithinAsync(TestDeadlines.Hang);
        Assert.AreEqual("ok", switched);
        Assert.IsNotNull(publication);
        await publication.WithinAsync(TestDeadlines.Hang);
        var after = await store.GetSessionSummaryAsync(id);
        Assert.IsNotNull(after);
        Assert.AreEqual("target", after.ProviderKey);
        Assert.AreEqual("target", (await store.GetStateAsync(id))!.ProviderKey);
        Assert.IsNull(after.PromptSuggestion);
        var selected = await runtime.ReadProviderSelectionAsync(id);
        Assert.IsNotNull(selected);
        Assert.AreEqual("ok", await runtime.SelectOwnedProviderAsync(selected, provider.Descriptor.ProviderId.Value).WithinAsync(TestDeadlines.Hang));
    }

    [TestMethod]
    public async Task PredictionFinishingDuringCatchUp_CannotRestoreTheOldPreview()
    {
        await using var root = new HeadlessTestRoot();
        var provider = new Provider(root.GlobalRoot);
        await using var host = await CreateHostAsync(root, provider);
        var session = await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Import");
        var id = session.SessionId;
        await SendAsync(host, id);
        var store = host.SessionViewCatalog.JournalStore.CreateSessionStore();
        var original = await store.GetSessionSummaryAsync(id);
        Assert.IsNotNull(original);
        var run = host.RuntimeService.LastRunIdOf(id);
        Assert.IsNotNull(run);
        var publisher = provider.Publisher;
        Assert.IsNotNull(publisher);

        // The provider computes the new position during the actor's append. Deliver the old result at that point.
        Task? publication = null;
        provider.External = new AgentExternalTurns(AgentExternalTurnsStatus.Read,
            [new AgentExternalTurn([
                new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("Outside")]),
                new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("External answer")]),
            ], AgentExternalTurnOrigin.Terminal, "cli", DateTimeOffset.UtcNow)], (_, _, _) =>
            {
                publication = publisher.PublishAsync(run.Value,
                    () => store.UpsertSessionAsync(original with { PromptSuggestion = "stale" }), CancellationToken.None);
                Assert.IsFalse(publication.IsCompleted);
                return JsonSerializer.SerializeToElement(1);
            });
        Assert.AreEqual("appended", await host.Commands.CatchUpExternalTurnsAsync(id).WithinAsync(TestDeadlines.Hang));
        Assert.IsNotNull(publication);
        await publication.WithinAsync(TestDeadlines.Hang);
        var after = await store.GetSessionSummaryAsync(id);
        Assert.IsNotNull(after);
        Assert.AreEqual("External answer", after.Summary);
        Assert.IsNull(after.PromptSuggestion);
    }

    [TestMethod]
    public async Task OnlyTheLatestCompletedRunOfTheCurrentAttachmentCanPublish()
    {
        await using var root = new HeadlessTestRoot();
        var provider = new Provider(root.GlobalRoot);
        await using var host = await CreateHostAsync(root, provider);
        var session = await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Superseded");
        var id = session.SessionId;
        await SendAsync(host, id);
        var first = host.RuntimeService.LastRunIdOf(id);
        Assert.IsNotNull(first);
        var publisher = provider.Publisher;
        Assert.IsNotNull(publisher);
        await SendAsync(host, id);
        var latest = host.RuntimeService.LastRunIdOf(id);
        Assert.IsNotNull(latest);
        Assert.AreNotEqual(first, latest);
        var calls = 0;
        Task PublishAsync() { calls++; return Task.CompletedTask; }
        await publisher.PublishAsync(first.Value, PublishAsync, CancellationToken.None).WithinAsync(TestDeadlines.Hang);
        await publisher.PublishAsync(latest.Value, PublishAsync, new CancellationToken(canceled: true)).WithinAsync(TestDeadlines.Hang);
        Assert.AreEqual(0, calls);
        await publisher.PublishAsync(latest.Value, PublishAsync, CancellationToken.None).WithinAsync(TestDeadlines.Hang);
        Assert.AreEqual(1, calls);
        Assert.IsTrue(await host.RuntimeService.DetachRuntimeSessionAsync(id).WithinAsync(TestDeadlines.Hang));
        await SendAsync(host, id);
        var resumed = host.RuntimeService.LastRunIdOf(id);
        Assert.IsNotNull(resumed);
        await publisher.PublishAsync(resumed.Value, PublishAsync, CancellationToken.None).WithinAsync(TestDeadlines.Hang);
        Assert.AreEqual(1, calls, "Even a matching run cannot authorize the old attachment.");
    }

    [TestMethod]
    [DataRow(true, true, "run the tests")]
    [DataRow(true, true, null)]
    [DataRow(false, true, null)]
    [DataRow(true, false, null)]
    public async Task OpeningOnlyPredictsOnceForANewHumanExternalTurn(bool human, bool sampled, string? suggestion)
    {
        await using var root = new HeadlessTestRoot();
        var provider = new Provider(root.GlobalRoot);
        await using var host = await CreateHostAsync(root, provider);
        var id = (await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Open")).SessionId;
        await SendAsync(host, id);
        // Opposite rates make a mix-up between a live answer and an imported one observable in either direction.
        await File.WriteAllTextAsync(host.CatalogOptions.ConfigPath, $"""
            [sessions]
            prompt_suggestion_mode = "separate"
            prompt_suggestion_sample_rate = {(sampled ? "0.0" : "1.0")}
            prompt_suggestion_catch_up_sample_rate = {(sampled ? "1.0" : "0.0")}
            """);
        host.AgentHub.SecretMasker!.Retain("private-value");
        provider.External = ExternalTurn(human);
        var requests = new List<AgentTurnRequest>();
        provider.Predict = (request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(ScriptedTurnProvider.Answer(JsonSerializer.Serialize(new { suggestion })));
        };

        Assert.AreEqual("appended", await host.Commands.CatchUpExternalTurnsAsync(id).WithinAsync(TestDeadlines.Hang));
        Assert.AreEqual("unchanged", await host.Commands.CatchUpExternalTurnsAsync(id).WithinAsync(TestDeadlines.Hang));
        var shown = await host.RuntimeService.GetShownStateAsync(id);
        Assert.IsNull(shown.Entry, "No session needs attaching to predict.");
        Assert.AreEqual(suggestion, shown.PromptSuggestion);
        Assert.HasCount(human && sampled ? 1 : 0, requests, "Neither reopening nor observation retries a missing suggestion.");
        if (!human || !sampled) return;
        var text = ((AgentMessagePart.Text)requests.Single().Conversation.Single().Parts.Single()).Value;
        StringAssert.Contains(text, "External answer");
        StringAssert.Contains(text, "Outside ***");
        Assert.IsFalse(text.Contains("private-value", StringComparison.Ordinal));
        var store = host.SessionViewCatalog.JournalStore.CreateSessionStore();
        var run = (await store.ReadTurnsAsync(id)).Turns.Last().RunId;
        Assert.AreEqual(suggestion is null ? null : run, shown.PromptSuggestionRunId);
        Assert.IsTrue((await store.ReadEventsAsync(id)).OfType<AgentSessionUpdateEvent>()
            .Any(static item => item.Usage?.LastOperation?.Initiator == "prompt-prediction"));
    }

    [TestMethod]
    [DataRow("local-command")]
    [DataRow("incomplete")]
    [DataRow("excluded-model")]
    public async Task ImportPreservesOutputWithoutPredictingFromAnIneligibleTurn(string kind)
    {
        await using var root = new HeadlessTestRoot();
        var provider = new Provider(root.GlobalRoot);
        await using var host = await CreateHostAsync(root, provider);
        var id = (await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Import")).SessionId;
        await SendAsync(host, id);
        var config = new CodeAltaConfigStore(host.CatalogOptions);
        config.SaveGlobalPromptSuggestionSettings(true, PromptSuggestionMode.Separate, null, null, null, null, ["served-alias"]);
        var external = ExternalTurn(human: true);
        var turn = external.Turns.Single() with
        {
            IsLocalCommand = kind == "local-command",
            IsIncomplete = kind == "incomplete",
            ReportedModel = kind == "excluded-model" ? "served-alias" : null,
        };
        provider.External = external with { Turns = [turn] };
        var attempts = 0;
        provider.Predict = (_, _) =>
        {
            attempts++;
            return Task.FromResult(ScriptedTurnProvider.Answer("""{"suggestion":"show tests"}"""));
        };

        Assert.AreEqual("appended", await host.Commands.CatchUpExternalTurnsAsync(id).WithinAsync(TestDeadlines.Hang));
        Assert.AreEqual(0, attempts);
        var store = host.SessionViewCatalog.JournalStore.CreateSessionStore();
        Assert.AreEqual("External answer", (await store.GetSessionSummaryAsync(id))?.Summary);
        var idle = (await store.ReadEventsAsync(id)).OfType<AgentSessionUpdateEvent>().Last(static item => item.Kind == AgentSessionUpdateKind.Idle);
        Assert.AreEqual(turn.IsLocalCommand, idle.IsLocalCommand);
        Assert.AreEqual(turn.IsIncomplete, idle.IsIncompleteTurn);
        if (!turn.IsLocalCommand && !turn.IsIncomplete) return;

        config.SaveGlobalPromptSuggestions(false);
        await SendAsync(host, id);
        var history = await store.ReadEventsAsync(id);
        var next = history.OfType<AgentSessionUpdateEvent>().Last(static item => item.Kind == AgentSessionUpdateKind.Idle);
        var context = AgentSession.PredictionHistory(history, next.RunId!.Value);
        Assert.IsNotEmpty(context);
        Assert.IsFalse(context.Any(message => message.RunId == idle.RunId));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ServedModelWithoutUsageIsExcludedLiveAndAfterReopening(bool deferred)
    {
        await using var root = new HeadlessTestRoot();
        var provider = new Provider(root.GlobalRoot);
        await using var host = await CreateHostAsync(root, provider);
        await File.WriteAllTextAsync(host.CatalogOptions.ConfigPath, $"""
            [sessions]
            prompt_suggestion_mode = "separate"
            prompt_suggestion_sample_rate = {(deferred ? "0.0" : "1.0")}
            prompt_suggestion_catch_up_sample_rate = 1.0
            prompt_suggestion_excluded_models = ["served-alias"]
            """);
        var id = (await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Alias")).SessionId;
        provider.Main = static (_, _) => Task.FromResult(ScriptedTurnProvider.Answer("done") with
        {
            Usage = null, ReportedModel = "served-alias", ProviderState = JsonSerializer.SerializeToElement(0),
        });
        var attempts = 0;
        provider.Predict = (_, _) =>
        {
            attempts++;
            return Task.FromResult(ScriptedTurnProvider.Answer("""{"suggestion":"show tests"}"""));
        };
        await SendAsync(host, id);
        Assert.IsTrue(await host.RuntimeService.DetachRuntimeSessionAsync(id).WithinAsync(TestDeadlines.Hang));
        var store = host.SessionViewCatalog.JournalStore.CreateSessionStore();
        var idle = (await store.ReadEventsAsync(id)).OfType<AgentSessionUpdateEvent>().Last(static item => item.Kind == AgentSessionUpdateKind.Idle);
        Assert.AreEqual(deferred ? "served-alias" : null, idle.DeferredPrediction?.ReportedModel);
        await host.Commands.CatchUpExternalTurnsAsync(id).WithinAsync(TestDeadlines.Hang);
        Assert.AreEqual(0, attempts);
    }

    [TestMethod]
    public async Task ManagedPolicyBlockingSends_AllowsImportWithoutSendingTheExternalTurnForPrediction()
    {
        await using var root = new HeadlessTestRoot();
        var provider = new Provider(root.GlobalRoot);
        await using var host = await CreateHostAsync(root, provider);
        var id = (await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Import")).SessionId;
        await SendAsync(host, id);
        new CodeAltaConfigStore(host.CatalogOptions).SaveGlobalPromptSuggestionMode(PromptSuggestionMode.Separate);
        provider.External = ExternalTurn(human: true);
        var requests = 0;
        provider.Predict = (_, _) =>
        {
            requests++;
            return Task.FromResult(ScriptedTurnProvider.Answer("""{"suggestion":"show tests"}"""));
        };
        host.RuntimeService.ManagedPolicies.Set("org:policy", new ManagedPolicy { Source = "Organization", FreshPolicyMissing = true });
        Assert.IsNotNull(host.RuntimeService.ManagedPolicies.Current.SendRefusal);

        Assert.AreEqual("appended", await host.Commands.CatchUpExternalTurnsAsync(id).WithinAsync(TestDeadlines.Hang));
        Assert.AreEqual(0, requests);
        var summary = await host.SessionViewCatalog.JournalStore.CreateSessionStore().GetSessionSummaryAsync(id);
        Assert.IsNotNull(summary);
        Assert.AreEqual("External answer", summary.Summary);
        Assert.IsNull(summary.PromptSuggestion);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task ImportedPredictionRecordsUsageAfterSettingsChangeOrNewPrompt(bool supersede, bool holdNewRun)
    {
        await using var root = new HeadlessTestRoot();
        var provider = new Provider(root.GlobalRoot);
        await using var host = await CreateHostAsync(root, provider);
        var id = (await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Reopen")).SessionId;
        await SendAsync(host, id);
        var config = new CodeAltaConfigStore(host.CatalogOptions);
        config.SaveGlobalPromptSuggestionMode(PromptSuggestionMode.Separate);
        provider.External = ExternalTurn(true);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<AgentTurnResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.Predict = (_, token) => { started.TrySetResult(token); return answer.Task; };
        var opening = host.Commands.CatchUpExternalTurnsAsync(id);
        var mainStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (holdNewRun) provider.Main = ScriptedTurnProvider.WaitThenReply(release.Task, "done", mainStarted);
        Task? sending = null;
        try
        {
            var token = await started.Task.WithinAsync(TestDeadlines.Hang);
            config.SaveGlobalPromptSuggestions(false);
            if (supersede)
            {
                sending = SendAsync(host, id);
                await (holdNewRun ? mainStarted.Task : sending).WithinAsync(TestDeadlines.Hang);
                Assert.IsTrue(token.IsCancellationRequested);
            }
            answer.TrySetResult(ScriptedTurnProvider.Answer("""{"suggestion":"too late"}"""));
            Assert.AreEqual("appended", await opening.WithinAsync(TestDeadlines.Hang));
        }
        finally
        {
            answer.TrySetCanceled();
            release.TrySetResult();
        }
        if (sending is not null) await sending.WithinAsync(TestDeadlines.Hang);
        var summary = await host.SessionViewCatalog.JournalStore.CreateSessionStore().GetSessionSummaryAsync(id);
        Assert.IsNotNull(summary);
        Assert.AreEqual(supersede ? "done" : "External answer", summary.Summary);
        Assert.IsNull(summary.PromptSuggestion);
        var updates = await host.SessionViewCatalog.JournalStore.CreateSessionStore().ReadUsageUpdatesAsync(id);
        Assert.HasCount(1, updates.Where(static update => update.Operation.Initiator == "prompt-prediction"));
    }

    [TestMethod]
    public async Task LivePredictionRemasksImportedMessagesAfterSecretRotation()
    {
        await using var root = new HeadlessTestRoot();
        var provider = new Provider(root.GlobalRoot);
        await using var host = await CreateHostAsync(root, provider);
        var settings = new CodeAltaConfigStore(host.CatalogOptions);
        settings.SaveGlobalPromptSuggestions(false);
        var id = (await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Import")).SessionId;
        await SendAsync(host, id);
        provider.External = ExternalTurn(true);
        Assert.AreEqual("appended", await host.Commands.CatchUpExternalTurnsAsync(id).WithinAsync(TestDeadlines.Hang));
        host.AgentHub.SecretMasker!.Retain("private-value");
        var transcript = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.Predict = (request, _) =>
        {
            transcript.TrySetResult(((AgentMessagePart.Text)request.Conversation.Single().Parts.Single()).Value);
            return Task.FromResult(ScriptedTurnProvider.Answer("""{"suggestion":null}"""));
        };
        settings.SaveGlobalPromptSuggestionMode(PromptSuggestionMode.Separate);
        settings.SaveGlobalPromptSuggestions(true);
        await SendAsync(host, id);
        var text = await transcript.Task.WithinAsync(TestDeadlines.Hang);
        StringAssert.Contains(text, "Outside ***");
        Assert.IsFalse(text.Contains("private-value", StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow("archive")]
    [DataRow("transfer")]
    [DataRow("withdraw")]
    public async Task DeferredPredictionCannotSurviveLossOfEligibility(string change)
    {
        await using var root = new HeadlessTestRoot();
        var provider = new Provider(root.GlobalRoot);
        await using var host = await CreateHostAsync(root, provider);
        await File.WriteAllTextAsync(host.CatalogOptions.ConfigPath, """
            [sessions]
            prompt_suggestion_mode = "separate"
            prompt_suggestion_sample_rate = 0.0
            prompt_suggestion_catch_up_sample_rate = 1.0
            """);
        var id = (await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Deferred")).SessionId;
        var attempts = 0;
        provider.Predict = (_, _) =>
        {
            attempts++;
            return Task.FromResult(ScriptedTurnProvider.Answer("""{"suggestion":"show tests"}"""));
        };
        await SendAsync(host, id);
        Assert.IsTrue(await host.RuntimeService.DetachRuntimeSessionAsync(id).WithinAsync(TestDeadlines.Hang));
        var store = host.SessionViewCatalog.JournalStore.CreateSessionStore();
        Assert.IsTrue((await store.ReadEventsAsync(id)).OfType<AgentSessionUpdateEvent>().Any(static update => update.DeferredPrediction is not null));
        if (change == "archive")
            Assert.AreEqual("ok", (await host.RuntimeService.SetSessionArchivedAsync(id, archived: true, withChildren: false)).Status);
        else if (change == "transfer")
        {
            foreach (var key in new[] { "target", "prediction-test" })
            {
                var before = await host.RuntimeService.ReadProviderSelectionAsync(id);
                Assert.IsNotNull(before);
                Assert.AreEqual("ok", await host.RuntimeService.SelectOwnedProviderAsync(before, key).WithinAsync(TestDeadlines.Hang));
            }
        }
        else await File.WriteAllTextAsync(host.CatalogOptions.ConfigPath, "[sessions]\nprompt_suggestion_mode = 'separate'\n");
        await host.Commands.CatchUpExternalTurnsAsync(id).WithinAsync(TestDeadlines.Hang);
        Assert.AreEqual(0, attempts);
        Assert.IsNull((await store.GetSessionSummaryAsync(id))?.PromptSuggestion);
    }

    private static AgentExternalTurns ExternalTurn(bool human)
    {
        List<AgentConversationMessage> messages = [];
        if (human) messages.Add(new(AgentConversationRole.User, [new AgentMessagePart.Text("Outside private-value")]));
        messages.Add(new(AgentConversationRole.Assistant, [new AgentMessagePart.Text("External answer")]));
        return new AgentExternalTurns(AgentExternalTurnsStatus.Read,
            [new AgentExternalTurn(messages, AgentExternalTurnOrigin.Terminal, "cli", DateTimeOffset.UtcNow,
                TriggerText: human ? null : "provider request")], static (_, _, _) => JsonSerializer.SerializeToElement(1));
    }

    private static async Task SendAsync(CodeAltaHost host, string id)
    {
        var receipt = host.Commands.AdmitSend(new(Guid.NewGuid().ToString("N"), id, "hello")).Receipt;
        Assert.IsNotNull(receipt);
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await receipt.Completion.WithinAsync(TestDeadlines.Hang)).Outcome);
        await host.RuntimeService.GetCurrentStateAsync(id).WithinAsync(TestDeadlines.Hang);
    }

    private static Task<CodeAltaHost> CreateHostAsync(HeadlessTestRoot root, Provider provider)
        => CodeAltaHost.CreateAsync(new CodeAltaHostOptions
        {
            GlobalRoot = root.GlobalRoot,
            CurrentProjectPath = root.ProjectRoot,
            IsHeadless = true,
            AutoApproveOwnedPermissions = true,
            ShowsPromptSuggestions = true,
            ConfigureModelProviders = registry =>
            {
                registry.RegisterOrReplace(provider.Descriptor, () => new Runtime(provider));
                registry.RegisterOrReplace(new(new("target"), "Target", "openai-responses"),
                    () => throw new AssertFailedException("Selecting a provider must not run it."));
            },
        }, CancellationToken.None);

    // Keep the publication capability issued to the actual session so the test can deliver a result in a chosen order.
    private sealed class Provider(string root)
    {
        public string Root { get; } = root;
        public IPredictionPublisher? Publisher { get; set; }
        public AgentExternalTurns External { get; set; } = AgentExternalTurns.Unchanged;
        public Func<AgentTurnRequest, CancellationToken, Task<AgentTurnResponse>>? Main { get; set; }
        public Func<AgentTurnRequest, CancellationToken, Task<AgentTurnResponse>>? Predict { get; set; }
        public ModelProviderDescriptor Descriptor { get; } = new(new("prediction-test"), "Prediction Test")
        {
            DefaultModelId = "test", SharesConversations = true,
        };
    }

    private sealed class Runtime : IModelProviderSessionRuntime, IAgentModelProviderRuntime
    {
        private readonly AgentRuntime _runtime;
        private readonly Provider _provider;
        public ModelProviderDescriptor Descriptor => _provider.Descriptor;
        public ModelProviderRuntimeDescriptor RuntimeDescriptor { get; } = new()
        {
            ProviderKey = "prediction-test", DisplayName = "Prediction Test", ProtocolFamily = "test",
            TransportKind = AgentTransportKind.OpenAIResponses,
        };
        public IModelProviderModelCatalog? ModelCatalog => null;

        public Runtime(Provider provider)
        {
            _provider = provider;
            _runtime = new AgentRuntime(Descriptor.ProviderId, Descriptor.DisplayName,
                new AgentRuntimeOptions { StateRootPath = provider.Root, Providers = [CreateProviderRegistration()] });
        }

        public AgentRuntimeProviderRegistration CreateProviderRegistration() => new() { Provider = RuntimeDescriptor, TurnExecutor = CreateTurnExecutor() };
        public IModelProviderTurnExecutor CreateTurnExecutor() => new Executor(_provider);

        private sealed class Executor(Provider provider) : IModelProviderTurnExecutor, IAgentProviderExternalTurns, IAgentProviderPromptPredictions
        {
            public Task<AgentTurnResponse> ExecuteTurnAsync(AgentTurnRequest request, Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate,
                CancellationToken cancellationToken = default)
                => request.IsStandalone ? provider.Predict!(request, cancellationToken)
                    : provider.Main?.Invoke(request, cancellationToken) ?? Task.FromResult(ScriptedTurnProvider.Answer("done") with { ProviderState = JsonSerializer.SerializeToElement(0) });

            public Task<AgentExternalTurns> ReadExternalTurnsAsync(AgentSessionState state, string workingDirectory, CancellationToken cancellationToken)
            {
                var read = provider.External;
                provider.External = AgentExternalTurns.Unchanged;
                return Task.FromResult(read);
            }
        }

        public Task<IAgentSession> CreateSessionAsync(AgentSessionCreateOptions options, CancellationToken cancellationToken = default)
        {
            _provider.Publisher = options.PredictionPublisher;
            return _runtime.CreateSessionAsync(options, cancellationToken);
        }

        public Task<IAgentSession> ResumeSessionAsync(string sessionId, AgentSessionResumeOptions options, CancellationToken cancellationToken = default)
        {
            _provider.Publisher = options.PredictionPublisher;
            return _runtime.ResumeSessionAsync(sessionId, options, cancellationToken);
        }

        public Task StartAsync(CancellationToken cancellationToken = default) => _runtime.StartAsync(cancellationToken);
        public Task StopAsync(CancellationToken cancellationToken = default) => _runtime.StopAsync(cancellationToken);
        public ValueTask DisposeAsync() => _runtime.DisposeAsync();
        public Task<ModelProviderProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new ModelProviderProbeResult { ProviderId = Descriptor.ProviderId, Availability = ModelProviderAvailability.Ready });
    }
}
