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
    public async Task PredictionAfterRestart_OmitsFailedOrIncompleteExchangeIncludingItsPartialAnswer(bool failed)
    {
        using var temp = TempDirectory.Create();
        var provider = new AnsweringProvider();
        provider.PredictionReply.SetResult("""{"suggestion":"show tests"}""");
        var settings = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.GlobalRoot });
        settings.SaveGlobalPromptSuggestionSettings(true, PromptSuggestionMode.Separate, null);
        string id;
        await using (var host = await CreateHostAsync(temp, provider, showsSuggestions: true))
        {
            id = (await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Unfinished")).SessionId;
            var first = true;
            provider.ForegroundAnswer = () =>
            {
                if (!first) throw new AgentTurnExecutionException(new AgentTurnFailure("Lost connection", IsContextOverflow: false));
                first = false;
                // The provider can fail after a durable block or end the answer at its token limit.
                return ScriptedTurnProvider.Answer("partial-marker") with { RequiresProviderFollowUp = failed, IsIncomplete = !failed };
            };
            var receipt = host.Commands.AdmitSend(new(Guid.NewGuid().ToString("N"), id, "initial-marker")).Receipt;
            Assert.IsNotNull(receipt);
            var outcome = (await receipt.Completion.WithinAsync(TestDeadlines.Hang)).Outcome;
            Assert.AreEqual(failed ? OwnedSessionCommandOutcome.Failed : OwnedSessionCommandOutcome.Completed, outcome);
            Assert.IsTrue(await host.RuntimeService.DetachRuntimeSessionAsync(id).WithinAsync(TestDeadlines.Hang));
            Assert.IsFalse(provider.PredictionStarted.Task.IsCompleted);
        }

        provider.ForegroundAnswer = null;
        provider.Reply = "Current answer";
        await using var reopened = await CreateHostAsync(temp, provider, showsSuggestions: true);
        var history = await reopened.SessionViewCatalog.JournalStore.CreateSessionStore().ReadEventsAsync(id);
        Assert.IsTrue(history.OfType<AgentContentCompletedEvent>().Any(static item => item.Content == "partial-marker"));
        if (failed) Assert.IsTrue(history.OfType<AgentErrorEvent>().Any());
        else Assert.IsTrue(history.OfType<AgentSessionUpdateEvent>().Any(static item => item.Kind == AgentSessionUpdateKind.Idle && item.IsIncompleteTurn));

        var offered = FirstSuggestionAsync(reopened, id);
        await SendAsync(reopened, id, "Current question");
        await offered.WithinAsync(TestDeadlines.Hang);
        var request = provider.Requests.Single(static item => item.IsPromptPrediction);
        var transcript = ((AgentMessagePart.Text)request.Conversation.Single().Parts.Single()).Value;
        StringAssert.Contains(transcript, "Current question");
        StringAssert.Contains(transcript, "Current answer");
        Assert.IsFalse(transcript.Contains("initial-marker", StringComparison.Ordinal));
        Assert.IsFalse(transcript.Contains("partial-marker", StringComparison.Ordinal));
    }
}
