using System.Net;
using System.Text;
using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.OpenAI;
using CodeAlta.Agent.Runtime;

namespace CodeAlta.Tests;

/// <summary>Exercise the SDK's real streaming parser and retry policy without contacting a provider.</summary>
[TestClass]
public sealed class OpenAIPromptPredictionTests
{
    [TestMethod]
    [DataRow("content_filter")]
    [DataRow("length")]
    [DataRow("stop")]
    public async Task Chat_EmptyForegroundTerminalKeepsTheUsageWithoutAnotherRequest(string finish)
    {
        using var handler = new Stub(Chat(finish, ""));
        var response = await ExecuteAsync(handler, responses: false, prediction: false);
        AssertOnlyUsage(handler, response);
        Assert.IsTrue(response.IsIncomplete);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Foreground_ReportsTheServedModelEvenWithoutUsage(bool responses)
    {
        var stream = responses
            ? Responses("completed", null).Replace(""","usage":{"input_tokens":12,"output_tokens":512,"total_tokens":524}""", "", StringComparison.Ordinal)
            : Chat("stop", "answer").Replace(""","usage":{"prompt_tokens":12,"completion_tokens":512,"total_tokens":524}""", "", StringComparison.Ordinal);
        using var handler = new Stub(stream.Replace("gpt-test", "served-model", StringComparison.Ordinal));
        var response = await ExecuteAsync(handler, responses, prediction: false);
        Assert.AreEqual("served-model", response.ReportedModel);
        Assert.IsNull(response.Usage?.LastOperation);
        Assert.IsFalse(response.IsIncomplete);
    }

    [TestMethod]
    public async Task Chat_ForegroundTextWithoutFinishReasonIsIncomplete()
    {
        using var handler = new Stub("""
            data: {"id":"c-1","object":"chat.completion.chunk","created":1,"model":"gpt-test","choices":[{"index":0,"delta":{"role":"assistant","content":"Here is how to"},"finish_reason":null}]}
            """ + "\n\n");
        var response = await ExecuteAsync(handler, responses: false, prediction: false);
        Assert.AreEqual(1, handler.Requests);
        Assert.AreEqual("Here is how to", response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
        Assert.IsTrue(response.IsIncomplete);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Responses_ReconstructedForegroundTextWithoutTerminalIsIncomplete(bool started)
    {
        var stream = started ? """
            data: {"type":"response.created","sequence_number":1,"response":{"id":"resp_1","object":"response","created_at":1,"model":"gpt-test","status":"in_progress","output":[]}}
            """ + "\n\n" : string.Empty;
        stream += """
            data: {"type":"response.output_item.done","sequence_number":2,"output_index":0,"item":{"id":"msg","type":"message","role":"assistant","status":"incomplete","content":[{"type":"output_text","text":"Here is how to","annotations":[]}]}}
            """ + "\n\n";
        using var handler = new Stub(stream);
        var response = await ExecuteAsync(handler, responses: true, prediction: false);
        Assert.AreEqual(1, handler.Requests);
        Assert.AreEqual("Here is how to", response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
        Assert.IsTrue(response.IsIncomplete);
    }

    [TestMethod]
    [DataRow("gpt-test", false)]
    [DataRow("gpt-test", true)]
    [DataRow("served-model", false)]
    [DataRow("served-model", true)]
    public async Task Chat_UsesTheAnswerModelOverProvisionalAndUsageHeaders(string model, bool withUsage)
    {
        var stream = """
            data: {"id":"c-1","object":"chat.completion.chunk","created":1,"model":"gpt-test","choices":[{"index":0,"delta":{"role":"assistant"},"finish_reason":null}]}

            data: {"id":"c-1","object":"chat.completion.chunk","created":1,"model":"SERVED","choices":[{"index":0,"delta":{"content":"answer"},"finish_reason":"stop"}]}
            """.Replace("SERVED", model, StringComparison.Ordinal) + "\n\n";
        if (withUsage)
            stream += """
                data: {"id":"c-1","object":"chat.completion.chunk","created":1,"model":"gpt-test","choices":[],"usage":{"prompt_tokens":12,"completion_tokens":3,"total_tokens":15}}
                """ + "\n\n";
        using var handler = new Stub(stream + "data: [DONE]\n\n");
        var response = await ExecuteAsync(handler, responses: false, prediction: false);
        Assert.AreEqual(model, response.ReportedModel);
        Assert.AreEqual(withUsage ? model : null, response.Usage?.LastOperation?.Model);
        Assert.IsFalse(response.IsIncomplete);
    }

    [TestMethod]
    [DataRow("content_filter", "")]
    [DataRow("content_filter", "partial")]
    [DataRow("length", "")]
    [DataRow("length", "partial")]
    [DataRow("stop", "")]
    [DataRow("stop", "   ")]
    public async Task Chat_EmptyOrFilteredTerminalKeepsTheUsageWithoutAnotherRequest(string finish, string content)
    {
        using var handler = new Stub(Chat(finish, content));
        var response = await ExecuteAsync(handler, responses: false);
        AssertOnlyUsage(handler, response);
    }

    [TestMethod]
    [DataRow("incomplete", "content_filter")]
    [DataRow("incomplete", "max_output_tokens")]
    [DataRow("failed", null)]
    public async Task Responses_UnsuccessfulTerminalKeepsTheUsageAndDiscardsPartialText(string status, string? reason)
    {
        using var handler = new Stub(Responses(status, reason));
        var response = await ExecuteAsync(handler, responses: true);
        AssertOnlyUsage(handler, response);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Prediction_NonTextTerminalKeepsUsageWithoutAnotherRequest(bool responses)
    {
        var stream = responses
            ? Responses("completed", null).Replace("""{"type":"output_text","text":"answer","annotations":[]}""",
                """{"type":"refusal","refusal":"No."}""", StringComparison.Ordinal)
            : Chat("stop", "No.").Replace("\"content\"", "\"refusal\"", StringComparison.Ordinal);
        using var handler = new Stub(stream);
        AssertOnlyUsage(handler, await ExecuteAsync(handler, responses));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Prediction_DoesNotRetryAnUnavailableProvider(bool responses)
    {
        using var handler = new Stub("""{"error":{"message":"Unavailable","type":"server_error"}}""", HttpStatusCode.ServiceUnavailable);
        await Assert.ThrowsExactlyAsync<AgentTurnExecutionException>(() => ExecuteAsync(handler, responses));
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
        var response = await ExecuteAsync(handler, responses, official);
        Assert.AreEqual(1, handler.Requests);
        Assert.AreEqual("answer", response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
        using var body = JsonDocument.Parse(handler.Body);
        Assert.AreEqual(official, body.RootElement.TryGetProperty("service_tier", out var tier));
        if (official) Assert.AreEqual("default", tier.GetString());
    }

    private static void AssertOnlyUsage(Stub handler, AgentTurnResponse response)
    {
        Assert.AreEqual(1, handler.Requests);
        Assert.IsEmpty(response.AssistantMessage.Parts);
        Assert.AreEqual(12L, response.Usage?.LastOperation?.InputTokens);
        Assert.AreEqual(512L, response.Usage?.LastOperation?.OutputTokens);
    }

    private static async Task<AgentTurnResponse> ExecuteAsync(Stub handler, bool responses, bool official = false, bool prediction = true)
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
            SystemMessage = "Suggest a next message", Tools = [], IsStandalone = prediction, IsPromptPrediction = prediction,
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
