using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Orchestration.Tests;

public sealed partial class SessionPromptSuggestionTests
{
    // Codex CLI and Claude Code leave the conversation with the provider when a saved thread is resumed.
    private sealed class KeptProvider : AnsweringProvider, IAgentProviderKeptConversation, IAgentProviderStandaloneTurns
    {
        public KeptProvider()
        {
            ForegroundAnswer = () => ScriptedTurnProvider.Answer(Reply) with
            {
                ProviderState = JsonElement.Parse("""{"threadId":"kept-1"}"""),
            };
        }

        public Task<AgentTurnResponse> ExecuteStandaloneTurnAsync(AgentTurnRequest request,
            Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate, CancellationToken cancellationToken)
            => ExecuteTurnAsync(request, onUpdate, cancellationToken);

        public Task<AgentCompactionOutcome> CompactAsync(AgentTurnRequest request, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    [TestMethod]
    public async Task DeferredThreadPredictionWaitsForTheLoadedSourceBeforeClaimingOnce()
    {
        using var temp = TempDirectory.Create();
        var provider = new SamplingProvider { Available = false };
        var options = new CatalogOptions { GlobalRoot = temp.GlobalRoot };
        await File.WriteAllTextAsync(options.ConfigPath, """
            [sessions]
            prompt_suggestion_mode = "codex_thread"
            prompt_suggestion_sample_rate = 0.0
            prompt_suggestion_catch_up_sample_rate = 1.0
            """);
        await using var host = await CreateHostAsync(temp, provider, showsSuggestions: true);
        var id = (await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Deferred")).SessionId;
        await SendAsync(host, id);
        await host.Commands.CatchUpExternalTurnsAsync(id).WithinAsync(TestDeadlines.Hang);
        var store = host.SessionViewCatalog.JournalStore.CreateSessionStore();
        Assert.IsFalse((await store.ReadEventsAsync(id)).OfType<AgentRawEvent>().Any(e => e.BackendEventType == "local.predictionClaim"));
        Assert.IsNull(provider.Sample);

        provider.Available = true;
        var offered = FirstSuggestionAsync(host, id);
        await host.Commands.CatchUpExternalTurnsAsync(id).WithinAsync(TestDeadlines.Hang);
        Assert.AreEqual("run tests", (await offered.WithinAsync(TestDeadlines.Hang)).Suggestion);
        await host.Commands.CatchUpExternalTurnsAsync(id).WithinAsync(TestDeadlines.Hang);
        Assert.HasCount(1, (await store.ReadEventsAsync(id)).OfType<AgentRawEvent>().Where(e => e.BackendEventType == "local.predictionClaim"));
    }

    [TestMethod]
    public async Task ReattachedPredictionKeepsThePreviousExchangeOfAProviderOwnedConversation()
    {
        using var temp = TempDirectory.Create();
        var provider = new KeptProvider();
        await using var host = await CreateHostAsync(temp, provider, showsSuggestions: true);
        var settings = new CodeAltaConfigStore(host.CatalogOptions);
        settings.SaveGlobalPromptSuggestions(false);
        var id = (await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Kept")).SessionId;
        await SendAsync(host, id, "first question");
        Assert.IsTrue(await host.RuntimeService.DetachRuntimeSessionAsync(id).WithinAsync(TestDeadlines.Hang));
        settings.SaveGlobalPromptSuggestionSettings(true, PromptSuggestionMode.Separate, null);
        provider.PredictionReply.SetResult("""{"suggestion":"show tests"}""");
        await SendAsync(host, id, "second question");
        await provider.PredictionStarted.Task.WithinAsync(TestDeadlines.Hang);
        var transcript = PredictionTranscript(provider);
        StringAssert.Contains(transcript, "first question");
        StringAssert.Contains(transcript, "second question");
    }

    [TestMethod]
    public async Task PredictionNeverUsesAnAttachmentAsTheTypedPromptEvenAfterRestart()
    {
        using var temp = TempDirectory.Create();
        var provider = new AnsweringProvider { Reply = "attachment-only answer" };
        provider.PredictionReply.SetResult("""{"suggestion":"show tests"}""");
        await using var host = await CreateHostAsync(temp, provider, showsSuggestions: true);
        new CodeAltaConfigStore(host.CatalogOptions).SaveGlobalPromptSuggestionMode(PromptSuggestionMode.Separate);
        var id = (await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Attachment")).SessionId;
        var request = new OwnedTextSendRequest(Guid.NewGuid().ToString("N"), id, "")
        {
            Attachments = [new AgentInputItem.Text("attachment-only text")],
        };
        var receipt = host.Commands.AdmitSend(request).Receipt;
        Assert.IsNotNull(receipt);
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await receipt.Completion.WithinAsync(TestDeadlines.Hang)).Outcome);
        Assert.IsTrue(await host.RuntimeService.DetachRuntimeSessionAsync(id).WithinAsync(TestDeadlines.Hang));
        Assert.IsFalse(provider.PredictionStarted.Task.IsCompleted);

        provider.Reply = "new answer";
        var offered = FirstSuggestionAsync(host, id);
        await SendAsync(host, id, "next question");
        await offered.WithinAsync(TestDeadlines.Hang);
        var transcript = PredictionTranscript(provider);
        StringAssert.Contains(transcript, "next question");
        Assert.IsFalse(transcript.Contains("attachment-only", StringComparison.Ordinal));
    }

    [TestMethod]
    public void PredictionDoesNotPairAnAssistantOnlyImportWithAnotherRunsPrompt()
    {
        var old = new AgentRunId("old");
        var orphan = new AgentRunId("orphan");
        var latest = new AgentRunId("latest");
        var now = DateTimeOffset.UtcNow;
        var user = new AgentContentCompletedEvent(ModelProviderIds.OpenAIResponses, "session", now, old,
            AgentContentKind.User, "input", null, "question", AgentSession.SerializeAgentInput(AgentInput.Text("question")));
        var answer = user with { Kind = AgentContentKind.Assistant, Content = "answer", Details = null };
        var idle = new AgentSessionUpdateEvent(user.ProviderId, "session", now, old, AgentSessionUpdateKind.Idle, null);
        AgentEvent[] history =
        [
            user, answer, idle,
            answer with { RunId = orphan, Content = "orphan" }, idle with { RunId = orphan },
            user with { RunId = latest }, answer with { RunId = latest }, idle with { RunId = latest },
        ];
        var messages = AgentSession.PredictionHistory(history, latest);
        Assert.HasCount(4, messages);
        Assert.IsFalse(messages.Any(item => item.RunId == orphan));
        Assert.IsEmpty(AgentSession.PredictionHistory(history, latest, usesProviderThread: true));
        var transcript = TranscriptPredictionContext.Transcript(history.OfType<AgentContentCompletedEvent>().ToArray());
        Assert.IsNotNull(transcript);
        Assert.IsFalse(transcript.Contains("orphan", StringComparison.Ordinal));
    }
}
