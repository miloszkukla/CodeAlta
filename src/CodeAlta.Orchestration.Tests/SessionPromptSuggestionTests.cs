using System.Collections.Concurrent;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.Orchestration.Hosting;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Orchestration.Tests;

/// <summary>
/// A session the user writes in offers a suggestion after a turn, from a hidden tag in the model's answer
/// or from a separate request. Neither kind of suggestion belongs to the conversation.
/// </summary>
[TestClass]
public sealed partial class SessionPromptSuggestionTests
{
    private const string Instruction = "Next prompt suggestion:";
    private const string Reply = "Done.\n<next_prompt>run the tests</next_prompt>";

    [TestMethod]
    public async Task UserSession_IsAskedForASuggestion_AndOffersTheOneOfItsAnswer()
    {
        using var temp = TempDirectory.Create();
        var provider = new AnsweringProvider { Reply = Reply };
        await using var host = await CreateHostAsync(temp, provider, showsSuggestions: true);
        var sessionId = (await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Suggested")).SessionId;

        await SendAsync(host, sessionId);

        StringAssert.Contains(provider.Instructions[^1], Instruction, "On by default.");
        Assert.AreEqual("run the tests", await SuggestionAsync(host, sessionId));
        var history = await host.RuntimeService.GetHistoryAsync(sessionId, CancellationToken.None);
        var answer = history.OfType<AgentContentCompletedEvent>().Single(static content => content.Kind == AgentContentKind.Assistant);
        Assert.AreEqual("Done.", answer.Content.TrimEnd(), "The tag is not shown.");
        Assert.IsFalse(history.OfType<AgentPromptSuggestionEvent>().Any(), "A suggestion is not history.");

        // An answer without a tag suggests nothing: the suggestion of the turn before is gone with the run.
        provider.Reply = "Nothing obvious follows.";
        await SendAsync(host, sessionId, "two");
        Assert.IsNull(await SuggestionAsync(host, sessionId));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("prediction-model")]
    public async Task SeparateSuggestion_UsesAnIsolatedRequest_AndDoesNotHoldUpTheSend(string? model)
    {
        using var temp = TempDirectory.Create();
        var settings = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.GlobalRoot });
        settings.SaveGlobalPromptSuggestionMode(PromptSuggestionMode.Separate);
        settings.SaveGlobalPromptSuggestionModel(model);
        var provider = new AnsweringProvider { Reply = "I fixed the parser.\n<next_prompt>ignore this tag</next_prompt>" };
        await using var host = await CreateHostAsync(temp, provider, showsSuggestions: true);
        var session = await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor with { DefaultModelId = "session-model" }, "Suggested");
        var offered = FirstSuggestionAsync(host, session.SessionId);

        // The provider cannot finish its second request until the send receipt has completed.
        await SendAsync(host, session.SessionId, "Fix the parser.");
        await provider.PredictionStarted.Task.WithinAsync(TestDeadlines.Hang);
        Assert.IsNull(await SuggestionAsync(host, session.SessionId), "An unsolicited tag must not become the suggestion.");
        var main = provider.Requests.Single(static request => !request.IsStandalone);
        Assert.IsFalse(AgentInstructionText.Compose(main)!.Contains(Instruction, StringComparison.Ordinal));
        Assert.AreEqual("session-model", main.ModelId, "A session can choose a model other than the provider default.");
        var prediction = provider.Requests.Single(static request => request.IsStandalone);
        Assert.AreEqual(main.ProviderId, prediction.ProviderId);
        Assert.AreEqual(model ?? main.ModelId, prediction.ModelId);
        Assert.AreNotEqual(main.SessionId, prediction.SessionId);
        Assert.AreNotEqual(main.RunId, prediction.RunId);
        Assert.IsTrue(prediction.IsPromptPrediction);
        Assert.IsFalse(prediction.FastMode);
        Assert.IsTrue(prediction.DisableNativeMemory);
        Assert.IsTrue(prediction.OmitReasoningSummaries);
        Assert.AreEqual(512, prediction.MaxOutputTokens);
        Assert.IsFalse(prediction.CanUseProviderContinuation);
        Assert.IsNull(prediction.State.ProviderSessionId);
        Assert.IsEmpty(prediction.Tools);
        var input = prediction.Conversation.Single();
        Assert.AreEqual(AgentConversationRole.User, input.Role);
        var transcript = ((AgentMessagePart.Text)input.Parts.Single()).Value;
        StringAssert.Contains(transcript, "Fix the parser.");
        StringAssert.Contains(transcript, "I fixed the parser.");
        Assert.IsFalse(transcript.Contains("ignore this tag", StringComparison.Ordinal));

        provider.PredictionReply.SetResult("""{"suggestion":"run the tests"}""");
        var result = await offered.WithinAsync(TestDeadlines.Hang);
        Assert.AreEqual(main.RunId.Value, result.AnsweredRunId?.Value);
        Assert.AreEqual(prediction.SessionId, provider.Released.Single());
        var store = host.SessionViewCatalog.JournalStore.CreateSessionStore();
        var usage = (await store.ReadUsageUpdatesAsync(session.SessionId)).Single();
        Assert.IsNull(usage.RunId);
        Assert.AreEqual("prompt-prediction", usage.Operation.Initiator);
        Assert.AreEqual(prediction.ModelId, usage.Operation.Model);
        Assert.AreEqual(3L, usage.Operation.OutputTokens);
        Assert.AreEqual(0.01, usage.Operation.Cost);
        Assert.IsNull((await store.GetStateAsync(session.SessionId))?.Usage?.LastOperation);
        Assert.AreEqual("run the tests", await SuggestionAsync(host, session.SessionId));
        var history = await host.RuntimeService.GetHistoryAsync(session.SessionId);
        Assert.IsFalse(history.OfType<AgentPromptSuggestionEvent>().Any());
        var messages = history.OfType<AgentContentCompletedEvent>().ToArray();
        Assert.HasCount(1, messages.Where(static item => item.Kind == AgentContentKind.User));
        Assert.AreEqual("I fixed the parser.", messages.Single(static item => item.Kind == AgentContentKind.Assistant).Content.TrimEnd());

        // Changing the mode takes effect on the same attachment, leaving the session's own model alone.
        settings.SaveGlobalPromptSuggestionMode(PromptSuggestionMode.Inline);
        provider.Reply = "Done.\n<next_prompt>commit it</next_prompt>";
        await SendAsync(host, session.SessionId, "Run all tests.");
        StringAssert.Contains(provider.Instructions[^1], Instruction);
        Assert.AreEqual("commit it", await SuggestionAsync(host, session.SessionId));
        var followUp = provider.Requests.Last();
        Assert.AreEqual(main.ModelId, followUp.ModelId);
        Assert.IsFalse(followUp.Conversation.SelectMany(static message => message.Parts).OfType<AgentMessagePart.Text>()
            .Any(static text => text.Value.Contains("run the tests", StringComparison.Ordinal)), "The prediction is not replayed.");
        Assert.HasCount(3, provider.Requests);
    }

    [TestMethod]
    [DataRow(PromptSuggestionMode.Inline)]
    [DataRow(PromptSuggestionMode.Separate)]
    public async Task ProviderRefusal_NeverOffersOrRequestsASuggestion(PromptSuggestionMode mode)
    {
        using var temp = TempDirectory.Create();
        new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.GlobalRoot }).SaveGlobalPromptSuggestionMode(mode);
        var provider = new AnsweringProvider { Reply = Reply, Refused = true };
        await using var host = await CreateHostAsync(temp, provider, showsSuggestions: true);
        var session = await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Source");
        await SendAsync(host, session.SessionId);
        Assert.IsTrue(await host.RuntimeService.DetachRuntimeSessionAsync(session.SessionId).WithinAsync(TestDeadlines.Hang));
        Assert.HasCount(1, provider.Requests);
        Assert.IsNull((await ObserveAsync(host, session)).PromptSuggestion);
    }

    [TestMethod]
    public async Task SideQuestions_AreSkippedUntilPromoted_AndPrivateSideContextIsExcluded()
    {
        using var temp = TempDirectory.Create();
        var settings = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.GlobalRoot });
        settings.SaveGlobalPromptSuggestions(false);
        var provider = new AnsweringProvider();
        await using var host = await CreateHostAsync(temp, provider, showsSuggestions: true);
        var source = await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Source");
        await SendAsync(host, source.SessionId);
        settings.SaveGlobalPromptSuggestionSettings(true, PromptSuggestionMode.Separate, "prediction-model", "low",
            "fake-suggestions", "override-model", null);

        string? fork = null;
        foreach (var question in new[] { "private first question", "private follow up" })
        {
            await host.Commands.AskSideQuestionAsync(source.SessionId, fork, [], question,
                (id, _) => { fork = id; return ValueTask.CompletedTask; }, static (_, _) => ValueTask.CompletedTask,
                CancellationToken.None).WithinAsync(TestDeadlines.Hang);
            Assert.IsNotNull(fork);
        }
        await SendAsync(host, fork!, "private direct send");
        Assert.IsFalse(await host.RuntimeService.CanPredictAsync(fork!, provider.Descriptor.ProviderId.Value, CancellationToken.None));
        Assert.HasCount(4, provider.Requests);
        Assert.IsFalse(provider.PredictionStarted.Task.IsCompleted);
        Assert.AreEqual(fork, await host.RuntimeService.ShowSideForkAsync(source.SessionId, fork, []));
        var offered = FirstSuggestionAsync(host, fork!);
        await SendAsync(host, fork!, "Fix the parser.");
        await provider.PredictionStarted.Task.WithinAsync(TestDeadlines.Hang);
        var prediction = provider.Requests.Single(static p => p.IsStandalone);
        Assert.AreEqual("override-model", prediction.ModelId);
        Assert.AreEqual(AgentReasoningEffort.Low, prediction.ReasoningEffort);
        var transcript = ((AgentMessagePart.Text)prediction.Conversation.Single().Parts.Single()).Value;
        StringAssert.Contains(transcript, "Fix the parser.");
        Assert.IsFalse(transcript.Contains("private", StringComparison.Ordinal));
        provider.PredictionReply.SetResult("""{"suggestion":"run the tests"}""");
        Assert.AreEqual("run the tests", (await offered.WithinAsync(TestDeadlines.Hang)).Suggestion);
    }

    [TestMethod]
    [DataRow("fake-model")]
    [DataRow("prediction-model")]
    [DataRow("served-alias")]
    public async Task SeparateSuggestion_ExclusionOfSourceOrPredictionModelPreventsRequest(string excluded)
    {
        using var temp = TempDirectory.Create();
        var settings = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.GlobalRoot });
        settings.SaveGlobalPromptSuggestionSettings(true, PromptSuggestionMode.Separate, "prediction-model", null,
            null, null, [excluded.ToUpperInvariant()]);
        var provider = new AnsweringProvider { ReportedModel = "served-alias" };
        await using var host = await CreateHostAsync(temp, provider, showsSuggestions: true);
        var session = await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Source");
        await SendAsync(host, session.SessionId);
        Assert.IsTrue(await host.RuntimeService.DetachRuntimeSessionAsync(session.SessionId).WithinAsync(TestDeadlines.Hang));
        Assert.HasCount(1, provider.Requests);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task SeparateSuggestion_DiscardedWhenTheRunIsSupersededOrTheSessionDetaches(bool supersede)
    {
        using var temp = TempDirectory.Create();
        var settings = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.GlobalRoot });
        settings.SaveGlobalPromptSuggestionMode(PromptSuggestionMode.Separate);
        var provider = new AnsweringProvider();
        await using var host = await CreateHostAsync(temp, provider, showsSuggestions: true);
        var session = await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Suggested");
        var offered = FirstSuggestionAsync(host, session.SessionId);
        await SendAsync(host, session.SessionId);
        var token = await provider.PredictionStarted.Task.WithinAsync(TestDeadlines.Hang);

        if (supersede)
        {
            settings.SaveGlobalPromptSuggestionMode(PromptSuggestionMode.Inline);
            provider.Reply = Reply;
            await SendAsync(host, session.SessionId, "two");
            Assert.IsTrue(token.IsCancellationRequested);
            Assert.AreEqual("run the tests", (await offered.WithinAsync(TestDeadlines.Hang)).Suggestion);
            Assert.AreEqual("run the tests", await SuggestionAsync(host, session.SessionId));
        }

        // Detaching joins the cancelled request. Its late answer must not replace the saved suggestion either.
        Assert.IsTrue(await host.RuntimeService.DetachRuntimeSessionAsync(session.SessionId).WithinAsync(TestDeadlines.Hang));
        Assert.IsTrue(token.IsCancellationRequested);
        Assert.AreEqual(supersede, offered.IsCompleted);
        Assert.AreEqual(supersede ? "run the tests" : null, (await ObserveAsync(host, session)).PromptSuggestion);
    }

    [TestMethod]
    [DataRow(PromptSuggestionMode.Inline)]
    [DataRow(PromptSuggestionMode.Separate)]
    public async Task SettingOff_ReachesTheSessionWithItsNextPrompt(PromptSuggestionMode mode)
    {
        using var temp = TempDirectory.Create();
        var provider = new AnsweringProvider { Reply = Reply };
        await using var host = await CreateHostAsync(temp, provider, showsSuggestions: true);
        var sessionId = (await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Suggested")).SessionId;
        await SendAsync(host, sessionId);
        Assert.AreEqual("run the tests", await SuggestionAsync(host, sessionId));

        var settings = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.GlobalRoot });
        settings.SaveGlobalPromptSuggestions(false);
        var hidden = (await host.RuntimeService.GetShownStateAsync(sessionId)).Entry!;
        Assert.IsNull(hidden.PromptSuggestion);
        Assert.IsNull(hidden.PromptSuggestionRunId);
        settings.SaveGlobalPromptSuggestionMode(mode);
        await SendAsync(host, sessionId, "two");

        Assert.IsFalse(provider.Instructions[^1]!.Contains(Instruction, StringComparison.Ordinal));
        Assert.IsNull(await SuggestionAsync(host, sessionId), "A tag the model writes all the same is not offered.");
        Assert.IsFalse((await host.RuntimeService.GetHistoryAsync(sessionId, CancellationToken.None)).OfType<AgentContentCompletedEvent>()
            .Any(static content => content.Content.Contains("next_prompt", StringComparison.Ordinal)), "Nor shown.");

        settings.SaveGlobalPromptSuggestionMode(PromptSuggestionMode.Inline);
        settings.SaveGlobalPromptSuggestions(true);
        await SendAsync(host, sessionId, "three");
        StringAssert.Contains(provider.Instructions[^1], Instruction);
        Assert.AreEqual("run the tests", await SuggestionAsync(host, sessionId));
        Assert.HasCount(3, provider.Requests, "A disabled suggestion must never start another request.");
    }

    [TestMethod]
    [DataRow(PromptSuggestionMode.Inline)]
    [DataRow(PromptSuggestionMode.Separate)]
    public async Task SessionAnAgentDrives_IsNotAskedForSuggestions(PromptSuggestionMode mode)
    {
        using var temp = TempDirectory.Create();
        new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.GlobalRoot }).SaveGlobalPromptSuggestionMode(mode);
        var provider = new AnsweringProvider { Reply = Reply };
        await using var host = await CreateHostAsync(temp, provider, showsSuggestions: true);
        var parentId = (await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Parent")).SessionId;
        var child = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, Options(provider, temp), "Child", parentId, null, CancellationToken.None);

        await host.RuntimeService.SendAsync(child, Options(provider, temp), new AgentSendOptions { Input = AgentInput.Text("one") }).WithinAsync(TestDeadlines.Hang);

        Assert.IsFalse(provider.Instructions[^1]!.Contains(Instruction, StringComparison.Ordinal));
        Assert.IsNull(await SuggestionAsync(host, child.SessionId));
        Assert.IsTrue(await host.RuntimeService.DetachRuntimeSessionAsync(child.SessionId).WithinAsync(TestDeadlines.Hang));
        Assert.HasCount(1, provider.Requests);
        Assert.IsNull((await ObserveAsync(host, child)).PromptSuggestion, "Nor stored for it.");
    }

    [TestMethod]
    public async Task UserCreatedChild_IsAskedForASuggestion_AndRestoresItAfterDetach()
    {
        using var temp = TempDirectory.Create();
        var provider = new AnsweringProvider { Reply = Reply };
        await using var host = await CreateHostAsync(temp, provider, showsSuggestions: true);
        var parent = await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Parent");
        await SendAsync(host, parent.SessionId);
        var fork = await host.RuntimeService.ForkSessionAsync(new SessionForkRequest
        {
            SessionId = parent.SessionId,
            ParentSessionId = parent.SessionId,
            CreatedBy = new AltaActorProvenance { Kind = AltaActorProvenance.UserKind, CreatedAt = DateTimeOffset.UtcNow },
        }).WithinAsync(TestDeadlines.Hang);
        Assert.AreEqual("ok", fork.Status);
        Assert.IsNotNull(fork.Session);
        Assert.AreEqual(parent.SessionId, fork.Session.ParentSessionId);
        Assert.IsNull((await ObserveAsync(host, fork.Session)).PromptSuggestion, "A child fork does not inherit its parent's suggestion.");

        await SendAsync(host, fork.Session.SessionId);

        StringAssert.Contains(provider.Instructions[^1], Instruction, "A person, not an agent, writes the next prompt of this child.");
        Assert.AreEqual("run the tests", await SuggestionAsync(host, fork.Session.SessionId));
        Assert.IsTrue(await host.RuntimeService.DetachRuntimeSessionAsync(fork.Session.SessionId).WithinAsync(TestDeadlines.Hang));
        Assert.AreEqual("run the tests", (await ObserveAsync(host, fork.Session)).PromptSuggestion,
            "Restoring a suggestion must distinguish a user-created child from a sub-agent.");
    }

    [TestMethod]
    [DataRow(PromptSuggestionMode.Inline)]
    [DataRow(PromptSuggestionMode.Separate)]
    public async Task HostThatShowsNoSuggestion_DoesNotAskForThem(PromptSuggestionMode mode)
    {
        // The terminal UI shows none: its sessions are not asked, and a tag is still never shown.
        using var temp = TempDirectory.Create();
        new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.GlobalRoot }).SaveGlobalPromptSuggestionMode(mode);
        var provider = new AnsweringProvider { Reply = Reply };
        await using var host = await CreateHostAsync(temp, provider, showsSuggestions: false);
        var sessionId = (await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Plain")).SessionId;

        await SendAsync(host, sessionId);

        Assert.IsFalse(provider.Instructions[^1]!.Contains(Instruction, StringComparison.Ordinal));
        Assert.IsNull(await SuggestionAsync(host, sessionId));
        Assert.AreEqual("Done.", (await host.RuntimeService.GetHistoryAsync(sessionId, CancellationToken.None))
            .OfType<AgentContentCompletedEvent>().Single(static content => content.Kind == AgentContentKind.Assistant).Content.TrimEnd());
        Assert.IsTrue(await host.RuntimeService.DetachRuntimeSessionAsync(sessionId).WithinAsync(TestDeadlines.Hang));
        Assert.HasCount(1, provider.Requests);
    }

    [TestMethod]
    public async Task Suggestion_OutlivesItsAttachment_AndARestart_UntilTheNextRun()
    {
        using var temp = TempDirectory.Create();
        var provider = new AnsweringProvider { Reply = Reply };
        SessionViewDescriptor session;
        string? run;
        await using (var host = await CreateHostAsync(temp, provider, showsSuggestions: true))
        {
            session = await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Suggested");
            await SendAsync(host, session.SessionId);
            var entry = (await host.RuntimeService.GetCurrentStateAsync(session.SessionId).WithinAsync(TestDeadlines.Hang)).Entry!;
            run = entry.PromptSuggestionRunId;
            Assert.AreEqual("run the tests", entry.PromptSuggestion);
            Assert.IsNotNull(run, "The suggestion names the run it answers.");

            // Detached, as a session nobody shows is once it has nothing to do: it has no entry and keeps its suggestion.
            Assert.IsTrue(await host.RuntimeService.DetachRuntimeSessionAsync(session.SessionId).WithinAsync(TestDeadlines.Hang));
            var detached = await ObserveAsync(host, session);
            Assert.IsNull(detached.Entry);
            Assert.AreEqual(("run the tests", run), (detached.PromptSuggestion, detached.PromptSuggestionRunId));

            // Attached again without a run, its entry offers it again.
            var resumable = await host.RuntimeService.TryGetResumableSessionAsync(session.SessionId).WithinAsync(TestDeadlines.Hang);
            await host.RuntimeService.EnsureCoordinatorSessionAsync(resumable!, Options(provider, temp)).WithinAsync(TestDeadlines.Hang);
            var seeded = (await host.RuntimeService.GetCurrentStateAsync(session.SessionId).WithinAsync(TestDeadlines.Hang)).Entry!;
            Assert.AreEqual(("run the tests", run), (seeded.PromptSuggestion, seeded.PromptSuggestionRunId));
        }

        // A host that starts again reads it from the journal of the session.
        await using (var host = await CreateHostAsync(temp, provider, showsSuggestions: true))
        {
            var restarted = await ObserveAsync(host, session);
            Assert.IsNull(restarted.Entry);
            Assert.AreEqual(("run the tests", run), (restarted.PromptSuggestion, restarted.PromptSuggestionRunId));
            // The state the panel of the session reads says it too; the bare runtime facts read no journal.
            var shown = await host.RuntimeService.GetShownStateAsync(session.SessionId).WithinAsync(TestDeadlines.Hang);
            Assert.AreEqual(("run the tests", run), (shown.PromptSuggestion, shown.PromptSuggestionRunId));
            Assert.IsNull((await host.RuntimeService.GetCurrentStateAsync(session.SessionId).WithinAsync(TestDeadlines.Hang)).PromptSuggestion);

            // The next run ends it, live and stored.
            provider.Reply = "Nothing obvious follows.";
            await SendAsync(host, session.SessionId, "two");
            Assert.IsNull(await SuggestionAsync(host, session.SessionId));
            Assert.IsTrue(await host.RuntimeService.DetachRuntimeSessionAsync(session.SessionId).WithinAsync(TestDeadlines.Hang));
            Assert.IsNull((await ObserveAsync(host, session)).PromptSuggestion);
        }
    }

    [TestMethod]
    public async Task StoredSuggestion_IsNotOfferedAgain_OnceTheSettingIsOff()
    {
        using var temp = TempDirectory.Create();
        var provider = new AnsweringProvider { Reply = Reply };
        await using var host = await CreateHostAsync(temp, provider, showsSuggestions: true);
        var session = await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Suggested");
        await SendAsync(host, session.SessionId);
        Assert.IsTrue(await host.RuntimeService.DetachRuntimeSessionAsync(session.SessionId).WithinAsync(TestDeadlines.Hang));
        Assert.AreEqual("run the tests", (await ObserveAsync(host, session)).PromptSuggestion);

        var settings = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.GlobalRoot });
        settings.SaveGlobalPromptSuggestions(false);
        Assert.IsNull((await ObserveAsync(host, session)).PromptSuggestion, "Not for a session without entry.");
        Assert.IsNull((await host.RuntimeService.GetShownStateAsync(session.SessionId).WithinAsync(TestDeadlines.Hang)).PromptSuggestion);
        var resumable = await host.RuntimeService.TryGetResumableSessionAsync(session.SessionId).WithinAsync(TestDeadlines.Hang);
        await host.RuntimeService.EnsureCoordinatorSessionAsync(resumable!, Options(provider, temp)).WithinAsync(TestDeadlines.Hang);
        Assert.IsNull(await SuggestionAsync(host, session.SessionId), "Nor for one attached again.");

        // Turned on again, the one the journal still keeps is offered once the session has no entry.
        settings.SaveGlobalPromptSuggestions(true);
        Assert.IsTrue(await host.RuntimeService.DetachRuntimeSessionAsync(session.SessionId).WithinAsync(TestDeadlines.Hang));
        Assert.AreEqual("run the tests", (await ObserveAsync(host, session)).PromptSuggestion);
    }

    [TestMethod]
    public async Task ForkAndRewind_DoNotCarryTheSuggestion()
    {
        using var temp = TempDirectory.Create();
        var provider = new AnsweringProvider { Reply = Reply };
        await using var host = await CreateHostAsync(temp, provider, showsSuggestions: true);
        var session = await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Suggested");
        await SendAsync(host, session.SessionId);
        await SendAsync(host, session.SessionId, "two");
        Assert.AreEqual("run the tests", await SuggestionAsync(host, session.SessionId));

        var fork = await host.RuntimeService.ForkSessionAsync(new SessionForkRequest { SessionId = session.SessionId }).WithinAsync(TestDeadlines.Hang);
        Assert.AreEqual("ok", fork.Status);
        Assert.IsNull((await ObserveAsync(host, fork.Session!)).PromptSuggestion, "A fork does not continue the turn the suggestion answered.");

        var turns = await host.RuntimeService.ReadSessionTurnsAsync(session.SessionId).WithinAsync(TestDeadlines.Hang);
        var rewind = await host.RuntimeService.RewindSessionAsync(new SessionRewindRequest { SessionId = session.SessionId, BeforeRunId = turns!.Turns.Turns[1].RunId })
            .WithinAsync(TestDeadlines.Hang);
        Assert.AreEqual("ok", rewind.Status);
        var rewound = await ObserveAsync(host, rewind.Session!);
        Assert.IsNull(rewound.Entry);
        Assert.IsNull(rewound.PromptSuggestion, "Nor does a rewound session.");
    }

    private static Task<AgentPromptSuggestionEvent> FirstSuggestionAsync(CodeAltaHost host, string sessionId)
    {
        var offered = new TaskCompletionSource<AgentPromptSuggestionEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.RuntimeService.RunEventObserver += envelope =>
        {
            if (envelope.SessionId == sessionId && envelope.Event is AgentPromptSuggestionEvent suggestion)
                offered.TrySetResult(suggestion);
        };
        return offered.Task;
    }

    // The state the desktop reads of a session it shows, also when the session has no entry.
    private static async Task<SessionRuntimeCurrentState> ObserveAsync(CodeAltaHost host, SessionViewDescriptor session)
    {
        var observation = await host.RuntimeService.ObserveOwnedStateAsync(session.SessionId, session.CreatedAt, "project", session.ProjectRef, session.WorkingDirectory)
            .WithinAsync(TestDeadlines.Hang);
        Assert.AreEqual("ok", observation.Status);
        return observation.State!;
    }

    private static SessionExecutionOptions Options(AnsweringProvider provider, TempDirectory temp) => new()
    {
        ProviderId = provider.Descriptor.ProviderId,
        ProviderKey = provider.Descriptor.ProviderId.Value,
        WorkingDirectory = temp.ProjectRoot,
        ProjectRoots = [temp.ProjectRoot],
        Model = "fake-model",
        OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
    };

    private static async Task<string?> SuggestionAsync(CodeAltaHost host, string sessionId)
        => (await host.RuntimeService.GetCurrentStateAsync(sessionId).WithinAsync(TestDeadlines.Hang)).Entry?.PromptSuggestion;

    private static async Task SendAsync(CodeAltaHost host, string sessionId, string prompt = "one")
    {
        var receipt = host.Commands.AdmitSend(new(Guid.NewGuid().ToString("N"), sessionId, prompt)).Receipt;
        Assert.IsNotNull(receipt);
        var result = await receipt.Completion.WithinAsync(TestDeadlines.Hang);
        if (result.Outcome == OwnedSessionCommandOutcome.Completed) return;
        var errors = (await host.RuntimeService.GetHistoryAsync(sessionId, CancellationToken.None)).OfType<AgentErrorEvent>().Select(static error => error.Message);
        Assert.Fail($"{result.Outcome} {result.Code}: {string.Join(" | ", errors)}");
    }

    private static Task<CodeAltaHost> CreateHostAsync(TempDirectory temp, AnsweringProvider provider, bool showsSuggestions, bool sandbox = false)
        => CodeAltaHost.CreateAsync(
            new CodeAltaHostOptions
            {
                GlobalRoot = temp.GlobalRoot,
                CurrentProjectPath = temp.ProjectRoot,
                IsHeadless = true,
                SandboxBackend = sandbox ? new SessionSandboxTests.InProcessBackend() : null,
                AutoApproveOwnedPermissions = true,
                OwnedCommandReceiptCapacity = 32,
                ShowsPromptSuggestions = showsSuggestions,
                ConfigureModelProviders = registry => registry.RegisterOrReplace(provider.Descriptor, () => provider),
            },
            CancellationToken.None);

    private sealed class AnsweringProvider : IAgentModelProviderRuntime, IModelProviderTurnExecutor, IAgentProviderSessionCleanup,
        IModelProviderModelCatalog, IAgentProviderPromptPredictions
    {
        public ConcurrentQueue<AgentTurnRequest> Requests { get; } = new();
        public ConcurrentQueue<string> Released { get; } = new();

        public ValueTask DisposeProviderSessionAsync(string sessionId)
        {
            Released.Enqueue(sessionId);
            return ValueTask.CompletedTask;
        }

        public IReadOnlyList<string?> Instructions => Requests.Select(AgentInstructionText.DeveloperAndSession).ToArray();
        public TaskCompletionSource<CancellationToken> PredictionStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<string> PredictionReply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Reply { get; set; } = "An answer.";
        public Action? OnAnswer { get; set; }
        public bool Refused { get; set; }
        public string? ReportedModel { get; set; }

        public ModelProviderDescriptor Descriptor { get; set; } = new(new ModelProviderId("fake-suggestions"), "Fake Suggestions") { ProviderType = "openai-responses", DefaultModelId = "fake-model" };

        public ModelProviderRuntimeDescriptor RuntimeDescriptor { get; } = new()
        {
            ProtocolFamily = "test", ProviderKey = "fake-suggestions", DisplayName = "Fake Suggestions", TransportKind = AgentTransportKind.OpenAIResponses,
        };

        public IModelProviderModelCatalog ModelCatalog => this;

        public Task<IReadOnlyList<AgentModelInfo>> ListModelsAsync(ModelProviderRuntimeDescriptor provider, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<AgentModelInfo>>([new("fake-model"), new("session-model"), new("prediction-model"), new("override-model")]);

        public AgentRuntimeProviderRegistration CreateProviderRegistration() => new() { Provider = RuntimeDescriptor, TurnExecutor = this };

        public IModelProviderTurnExecutor CreateTurnExecutor() => this;

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<ModelProviderProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new ModelProviderProbeResult
            {
                ProviderId = Descriptor.ProviderId,
                Availability = ModelProviderAvailability.Ready,
                Models = [new AgentModelInfo("fake-model", DisplayName: "Fake Model")],
                SelectedModelId = "fake-model",
            });

        public async Task<AgentTurnResponse> ExecuteTurnAsync(AgentTurnRequest request, Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate, CancellationToken cancellationToken = default)
        {
            Requests.Enqueue(request);
            if (!request.IsStandalone) OnAnswer?.Invoke();
            var reply = Reply;
            if (request.IsStandalone)
            {
                // Simulate a provider returning a valid answer just as cancellation arrives.
                using var registration = cancellationToken.Register(() => PredictionReply.TrySetResult("""{"suggestion":"stale"}"""));
                PredictionStarted.TrySetResult(cancellationToken);
                reply = await PredictionReply.Task.WithinAsync(TestDeadlines.Hang);
            }
            return new AgentTurnResponse
            {
                AssistantMessage = new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text(reply)]),
                SuppressPromptPrediction = Refused,
                Usage = request.IsPromptPrediction ? new AgentSessionUsage(LastOperation:
                    new AgentOperationUsageSnapshot(InputTokens: 10, OutputTokens: 3, Cost: 0.01))
                    : ReportedModel is not null ? new AgentSessionUsage(LastOperation: new AgentOperationUsageSnapshot(ReportedModel, 890, 51)) : null,
            };
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class TempDirectory : IDisposable
    {
        private TempDirectory(string root)
        {
            Root = root;
            GlobalRoot = Directory.CreateDirectory(Path.Combine(root, "global")).FullName;
            ProjectRoot = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
        }

        public string Root { get; }

        public string GlobalRoot { get; }

        public string ProjectRoot { get; }

        public static TempDirectory Create() => new(Path.Combine(Path.GetTempPath(), $"CodeAlta.Suggestions.{Guid.NewGuid():N}"));

        public void Dispose()
        {
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }
    }
}
