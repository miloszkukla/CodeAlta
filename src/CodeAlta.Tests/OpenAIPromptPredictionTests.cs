using System.Net;
using System.Text;
using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.OpenAI;
using CodeAlta.Agent.OpenAI.Codex;
using CodeAlta.Agent.Runtime;

namespace CodeAlta.Tests;

/// <summary>Exercise the SDK's real streaming parser and retry policy without contacting a provider.</summary>
[TestClass]
public sealed class OpenAIPromptPredictionTests
{
    [TestMethod]
    [DataRow(null, false)]
    [DataRow("{}", false)]
    [DataRow("""{"flagged":false,"blocked":false}""", false)]
    [DataRow("""{"blocked":true}""", true)]
    [DataRow("""{"prompt":{"a":{"outputs":[{"results":[{"_modapi_scores":{"risk":1}}]}]}}}""", false)]
    [DataRow("""{"prompt":{"a":{"outputs":[{"results":[{},{"labels":["review"]}]}]}}}""", true)]
    [DataRow("""{"generation":{"a":{"outputs":[{"results":[{"blocked":true}]}]}}}""", true)]
    [DataRow("""{"generation":{"a":{"outputs":[{"results":[{"labels":false}]}]}}}""", true)]
    [DataRow("""{"prompt":{"a":{"outputs":[{"results":[{"_modapi_scores":{"risk":"invalid"}}]}]}}}""", true)]
    [DataRow("""{"flagged":true,"flagged":false}""", true)]
    [DataRow("""{"prompt":{}""", true)]
    [DataRow("""{"prompt":[]}""", true)]
    [DataRow("null", true)]
    public void PredictionModeration_DefaultUsesLabelsAndFlagsWithoutGuessingScoreThresholds(string? metadata, bool blocked)
        => Assert.AreEqual(blocked, OpenAIPromptPredictionModerationPolicy.Default.Suppresses(metadata));

    [TestMethod]
    public void PredictionModeration_TruncatedMetadataSuppressesWithoutPersistingItsContents()
    {
        var data = JsonSerializer.Serialize(new { metadata = new { openai_chatgpt_moderation_metadata = new
        {
            description = new string('x', 5000), flagged = true,
        } } });
        foreach (var body in new[] { data, data[..256] })
        {
            var parsed = CodexProtocolEventParser.Parse(CodexProtocolTransport.Http, BinaryData.FromString(body), "response.metadata");
            Assert.IsTrue(OpenAIPromptPredictionModerationPolicy.Default.Suppresses(parsed.Metadata.TurnModeration));
            Assert.DoesNotContain("description", JsonSerializer.Serialize(parsed.Metadata));
        }
    }

    [TestMethod]
    [DataRow("content_filter", "")]
    [DataRow("content_filter", "partial")]
    [DataRow("length", "")]
    [DataRow("length", "partial")]
    [DataRow("stop", "")]
    public async Task Chat_EmptyOrFilteredTerminalKeepsTheUsageWithoutAnotherRequest(string finish, string content)
    {
        using var handler = new Stub(Chat(finish, content));
        var response = await PredictAsync(handler, responses: false);
        AssertSuppressed(handler, response);
    }

    [TestMethod]
    [DataRow("content_filter")]
    [DataRow("max_output_tokens")]
    public async Task Responses_IncompleteTerminalKeepsTheUsageAndDiscardsPartialText(string reason)
    {
        using var handler = new Stub(Responses("incomplete", reason));
        var response = await PredictAsync(handler, responses: true);
        AssertSuppressed(handler, response);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Prediction_DoesNotRetryAnUnavailableProvider(bool responses)
    {
        using var handler = new Stub("""{"error":{"message":"Unavailable","type":"server_error"}}""", HttpStatusCode.ServiceUnavailable);
        await Assert.ThrowsExactlyAsync<AgentTurnExecutionException>(() => PredictAsync(handler, responses));
        Assert.AreEqual(1, handler.Requests);
    }

    [TestMethod]
    [DataRow(false, true)]
    [DataRow(false, false)]
    [DataRow(true, true)]
    [DataRow(true, false)]
    public async Task Prediction_UsesTheStandardTierOnlyOnTheOfficialApi(bool responses, bool official)
    {
        using var handler = new Stub(responses ? Responses("completed", null) : Chat("stop", "answer"));
        var response = await PredictAsync(handler, responses, official);
        Assert.AreEqual(1, handler.Requests);
        Assert.IsFalse(response.SuppressPromptPrediction);
        Assert.AreEqual("answer", response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
        using var body = JsonDocument.Parse(handler.Body);
        Assert.AreEqual(official, body.RootElement.TryGetProperty("service_tier", out var tier));
        if (official) Assert.AreEqual("default", tier.GetString());
    }

    private static void AssertSuppressed(Stub handler, AgentTurnResponse response)
    {
        Assert.AreEqual(1, handler.Requests);
        Assert.IsTrue(response.SuppressPromptPrediction);
        Assert.IsEmpty(response.AssistantMessage.Parts);
        Assert.AreEqual(12L, response.Usage?.LastOperation?.InputTokens);
        Assert.AreEqual(512L, response.Usage?.LastOperation?.OutputTokens);
    }

    private static async Task<AgentTurnResponse> PredictAsync(Stub handler, bool responses, bool official = false)
    {
        using var client = new HttpClient(handler, disposeHandler: false);
        var options = new OpenAIProviderOptions
        {
            ProviderKey = "openai", ApiKey = "test-key", BaseUri = official ? null : new Uri("https://stub.invalid/v1/"),
            HttpClient = client, RetryDelayAsync = static (_, _) => Task.CompletedTask,
        };
        var request = new AgentTurnRequest
        {
            Provider = new ModelProviderRuntimeDescriptor
            {
                ProtocolFamily = "openai", ProviderKey = "openai", DisplayName = "OpenAI",
                TransportKind = responses ? AgentTransportKind.OpenAIResponses : AgentTransportKind.OpenAIChatCompletions,
            },
            ProviderId = new("openai"), SessionId = "prediction", RunId = new("prediction"), ModelId = "gpt-test",
            SystemMessage = "Suggest a next message", Tools = [], IsStandalone = true, IsPromptPrediction = true,
            MaxOutputTokens = 512, FastMode = false, OmitReasoningSummaries = true, DisableNativeMemory = true,
            Conversation = [new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("Hello")])],
            State = new AgentSessionState { SessionId = "prediction", ProtocolFamily = "openai", ProviderKey = "openai", UpdatedAt = DateTimeOffset.UtcNow },
        };
        if (!responses)
            return await new OpenAIChatTurnExecutor(options).ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask);
        await using var executor = new OpenAIResponsesTurnExecutor(options);
        return await executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask);
    }

    private static string Chat(string finish, string content) => """
        data: {"id":"c-1","object":"chat.completion.chunk","created":1,"model":"gpt-test","choices":[{"index":0,"delta":{"role":"assistant","content":"TEXT"},"finish_reason":"FINISH"}]}

        data: {"id":"c-1","object":"chat.completion.chunk","created":1,"model":"gpt-test","choices":[],"usage":{"prompt_tokens":12,"completion_tokens":512,"total_tokens":524}}

        data: [DONE]
        """.Replace("TEXT", content, StringComparison.Ordinal).Replace("FINISH", finish, StringComparison.Ordinal) + "\n\n";

    private static string Responses(string status, string? reason) => """
        data: {"type":"response.STATUS","sequence_number":1,"response":{"id":"resp_1","object":"response","created_at":1,"model":"gpt-test","status":"STATUS","incomplete_details":DETAILS,"output":[{"type":"message","id":"msg","role":"assistant","status":"completed","content":[{"type":"output_text","text":"answer","annotations":[]}]}],"usage":{"input_tokens":12,"output_tokens":512,"total_tokens":524}}}
        """.Replace("STATUS", status, StringComparison.Ordinal)
            .Replace("DETAILS", reason is null ? "null" : $"{{\"reason\":\"{reason}\"}}", StringComparison.Ordinal) + "\n\n";

    private sealed class Stub(string response, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public int Requests { get; private set; }
        public string Body { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(response, Encoding.UTF8, status == HttpStatusCode.OK ? "text/event-stream" : "application/json"),
            };
        }
    }
}
