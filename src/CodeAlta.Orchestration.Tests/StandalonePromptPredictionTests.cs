using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Orchestration.Tests;

[TestClass]
public sealed class StandalonePromptPredictionTests
{
    [TestMethod]
    public void Parse_RequiresOneShortSuggestionAndAllowsAbstention()
    {
        Assert.AreEqual("run the tests", StandalonePromptPrediction.Parse("""{"suggestion":" run the tests "}"""));
        foreach (var answer in new[]
        {
            "", "just some text", "{}", "null", """{"suggestion":null}""", """{"suggestion":9}""",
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
        var transcript = StandalonePromptPrediction.Transcript([automated, assistant with { Content = "private result" }, user, assistant]);
        Assert.IsNotNull(transcript);
        StringAssert.Contains(transcript, "What happened?");
        StringAssert.Contains(transcript, "Done.");
        Assert.IsFalse(transcript.Contains("private", StringComparison.Ordinal));
        Assert.IsLessThan(2200, transcript.Length);
        Assert.IsNull(StandalonePromptPrediction.Transcript([assistant]));
        var imageOnly = user with { Details = AgentSession.SerializeAgentInput(new AgentInput([image, plugin])) };
        Assert.IsNull(StandalonePromptPrediction.Transcript([imageOnly, assistant]));
        Assert.IsNull(StandalonePromptPrediction.Transcript([user with { Details = null }, assistant]));
    }
}
