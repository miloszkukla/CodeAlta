using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Orchestration.Tests;

[TestClass]
public sealed class StandalonePromptPredictionTests
{
    [TestMethod]
    public void Parse_RequiresOneShortSuggestionAndAllowsAbstention()
    {
        Assert.AreEqual("run the tests", StandalonePromptPrediction.Parse("""{"suggestion":" run the tests "}""")?.Suggestion);
        Assert.IsTrue(StandalonePromptPrediction.Parse("""{"suggestion":null}""") is { Suggestion: null });
        var scored = StandalonePromptPrediction.Parse("""{"suggestion":"test it","confidence_score":0.8,"p_iqv3_low":0.1}""");
        Assert.AreEqual(new StandalonePromptPrediction.Prediction("test it", 0.8, 0.1), scored);
        Assert.AreEqual("test it", StandalonePromptPrediction.Parse("""{"suggestion":"test it","confidence_score":"?"}""")?.Suggestion);
        StringAssert.StartsWith(StandalonePromptPrediction.Instructions(2), StandalonePromptPrediction.Instructions(1));
        foreach (var answer in new[]
        {
            "", "just some text", "{}", "null", """{"suggestion":9}""",
            """{"suggestion":"line one\nline two"}""", """{"suggestion":"first","suggestion":"second"}""",
            """{"suggestion":"ok"} trailing text""", """{"suggestion":"   "}""",
            "{\"suggestion\":\"" + new string('x', AgentPromptSuggestionEvent.MaximumLength + 1) + "\"}",
        })
            Assert.IsNull(StandalonePromptPrediction.Parse(answer), answer);
    }

    [TestMethod]
    public void Transcript_UsesOnlyTypedTextAndBoundsLongAnswers()
    {
        var image = new AgentInputItem.ImageUrl("https://example.invalid/private");
        var plugin = new AgentInputItem.Text("Plugin-provided per-turn context:\n- user: private plugin note");
        var input = new AgentInput([new AgentInputItem.HostContext("context", "private host note"),
            new AgentInputItem.Text("What happened?"), new AgentInputItem.Text("private text attachment"), image, plugin]);
        var user = new AgentContentCompletedEvent(ModelProviderIds.OpenAIResponses, "session", DateTimeOffset.UtcNow, null,
            AgentContentKind.User, "user", null, AgentSession.RenderUserInput(input.Items), AgentSession.SerializeAgentInput(input));
        var assistant = user with { Kind = AgentContentKind.Assistant, Content = new string('x', 5000) + "Done.", Details = null };
        var automated = user with { Provenance = AgentPromptProvenance.Automation, Content = "private reminder", Details = null };
        var transcript = TranscriptPredictionContext.Transcript([automated, assistant with { Content = "private result" }, user, assistant]);
        Assert.IsNotNull(transcript);
        StringAssert.Contains(transcript, "What happened?");
        StringAssert.Contains(transcript, "Done.");
        Assert.IsFalse(transcript.Contains("private", StringComparison.Ordinal));
        Assert.IsLessThan(2200, transcript.Length);
        Assert.IsNull(TranscriptPredictionContext.Transcript([assistant]));
        var legacy = user with { Content = "[CodeAlta peer-agent message]\nSource session: agent" };
        Assert.IsNull(TranscriptPredictionContext.Transcript([legacy, assistant]));
        var imageOnly = user with { Details = AgentSession.SerializeAgentInput(new AgentInput([image, plugin])) };
        Assert.IsNull(TranscriptPredictionContext.Transcript([imageOnly, assistant]));
        Assert.IsNull(TranscriptPredictionContext.Transcript([user with { Details = null }, assistant]));
    }

    [TestMethod]
    public void Eligibility_RequiresAnInteractiveUnrestrictedSourceAndASampledTurn()
    {
        var policy = new SessionPredictionEligibility("source", new(true, PromptSuggestionMode.Separate, null));
        AgentSendOptions Send(string? provenance = null) => new() { Input = AgentInput.Text("Explain the parser."), Provenance = provenance };
        Assert.IsTrue(policy.Allows(Send(), null, false, false, "model"));
        Assert.IsTrue(policy.Allows(Send(AgentPromptProvenance.UserAnswer), null, false, false, "model"));
        Assert.IsFalse(policy.Allows(Send(), "Plan", false, false, "model"));
        Assert.IsFalse(policy.Allows(Send(), null, true, false, "model"));
        Assert.IsFalse(policy.Allows(Send(), null, false, true, "model"));
        Assert.IsFalse(policy.Allows(Send(AgentPromptProvenance.SideQuestion), null, false, false, "model"));
        Assert.IsFalse(policy.Allows(Send(AgentPromptProvenance.Automation), null, false, false, "model"));
        var never = policy with { Settings = policy.Settings with { SampleRate = 0 } };
        Assert.AreEqual(PredictionTiming.Skip, never.Sample());
        Assert.AreEqual(PredictionTiming.Live, policy.Sample());
        Assert.AreEqual(PredictionTiming.OnOpen, (never with { Settings = never.Settings with { CatchUpSampleRate = 1 } }).Sample());
        Assert.IsFalse((policy with { EffectiveMode = "plan" }).Allows(Send(), null, false, false, "model"));
    }

    [TestMethod]
    public void Safety_RejectsFlaggedSourcesAndUnsafeSuggestionsBeforePublication()
    {
        var run = new AgentRunId("last");
        var state = new AgentSessionState { SessionId = "session", UpdatedAt = DateTimeOffset.UtcNow };
        var user = new AgentContentCompletedEvent(ModelProviderIds.OpenAIResponses, "session", DateTimeOffset.UtcNow, run,
            AgentContentKind.User, "user", null, "question", AgentSession.SerializeAgentInput(AgentInput.Text("question")));
        var answer = user with { Kind = AgentContentKind.Assistant, Content = "answer", Details = null };
        var input = new AgentPredictionInput(run, "model", "", state, [user, answer]);
        var safety = PredictionSafetyPolicy.Instance;
        Assert.IsTrue(safety.AllowsSource(input));
        Assert.IsTrue(safety.AllowsSuggestion("run the tests"));
        using var flagged = JsonDocument.Parse("""{"moderation":{"flagged":true}}""");
        Assert.IsFalse(safety.AllowsSource(input with { Messages = [user, answer with { Details = flagged.RootElement }] }));
        foreach (var text in new[] { "Yes!", "I approve that", "rm -rf /tmp/stuff", "git reset --hard", "API key: secret", "go\u202e now" })
            Assert.IsFalse(safety.AllowsSuggestion(text), text);
        var context = TranscriptPredictionContext.Instance;
        Assert.IsNotNull(context.GetTranscript(input));
        Assert.IsNull(context.GetTranscript(input with { RunId = new AgentRunId("stale") }));
        Assert.IsNull(context.GetTranscript(input with { Messages = [user with { RunId = new("other") }, answer] }));
    }

    [TestMethod]
    public void Abstention_StillRecordsTheProviderReportedCost()
    {
        var result = new AgentPredictionResult(null, new AgentOperationUsageSnapshot("prediction-model", 123, 7, Cost: 0.02));
        var update = result.UsageEvent(ModelProviderIds.OpenAIResponses, "source");
        Assert.IsNull(update!.RunId);
        Assert.AreEqual("prompt-prediction", update.Usage!.LastOperation!.Initiator);
        Assert.AreEqual(0.02, update.Usage.LastOperation.Cost);
        Assert.IsTrue(update.Usage.LastOperation.IsTemporaryOverride);
        Assert.IsNull(update.Usage.Window);
    }
}
