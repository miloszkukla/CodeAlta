using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using CodeAlta.Codex;
using CodeAlta.Codex.Generator;

namespace CodeAlta.Codex.Tests;

[TestClass]
public sealed class CodexProtocolTests
{
    [TestMethod]
    public void Generator_IsDeterministic_AndMatchesCheckedInSchemaHash()
    {
        var path = Path.Combine(Path.GetTempPath(), "codealta-codex-generation-" + Guid.NewGuid().ToString("N"));
        try
        {
            var schema = Path.Combine(AppContext.BaseDirectory, "protocol.json");
            ProtocolGenerator.Generate(schema, path);
            var original = Directory.GetFiles(path).ToDictionary(file => Path.GetFileName(file)!, File.ReadAllText);
            ProtocolGenerator.Generate(schema, path);
            foreach (var file in Directory.GetFiles(path))
            {
                Assert.AreEqual(original[Path.GetFileName(file)], File.ReadAllText(file));
                Assert.AreEqual(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "generated", Path.GetFileName(file))), File.ReadAllText(file));
            }
            Assert.AreEqual(5, original.Count);
            StringAssert.Contains(original["CodexProtocol.Metadata.gen.cs"], CodexProtocol.SchemaSha256);
            StringAssert.Contains(original["CodexClient.Methods.gen.cs"], "Task<TurnStartResponse> TurnStartAsync(TurnStartParams");
            StringAssert.Contains(original["CodexProtocol.Dispatch.gen.cs"], "CodexServerRequest<DynamicToolCallParams, DynamicToolCallResponse>");
        }
        finally { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
    }

    [TestMethod]
    public void Import_PrunesUnusedDefinitions_AndProducesDeterministicSnapshot()
    {
        var path = Path.Combine(Path.GetTempPath(), "codealta-codex-import-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        try
        {
            var snapshot = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "protocol.json")))!;
            var definitions = snapshot["definitions"]!.DeepClone().AsObject();
            definitions["v2"] = new JsonObject();
            definitions["UnusedDefinition"] = new JsonObject { ["type"] = "string" };
            foreach (var group in snapshot["methods"]!.AsArray().GroupBy(n => n!["kind"]!.GetValue<string>()))
            {
                var variants = new JsonArray();
                foreach (var method in group)
                {
                    var properties = new JsonObject { ["method"] = new JsonObject { ["enum"] = new JsonArray(method!["method"]!.DeepClone()) } };
                    if (method["parameters"] is JsonValue parameters) properties["params"] = new JsonObject { ["$ref"] = "#/definitions/" + parameters.GetValue<string>() };
                    variants.Add(new JsonObject { ["properties"] = properties });
                }
                definitions[group.Key] = new JsonObject { ["oneOf"] = variants };
            }
            File.WriteAllText(Path.Combine(path, "codex_app_server_protocol.schemas.json"), new JsonObject { ["definitions"] = definitions }.ToJsonString());
            var first = Path.Combine(path, "first.json");
            var second = Path.Combine(path, "second.json");
            ProtocolGenerator.Import(path, first, "0.162.1");
            ProtocolGenerator.Import(path, second, "0.162.1");
            Assert.AreEqual(File.ReadAllText(first), File.ReadAllText(second));
            Assert.AreEqual(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "protocol.json")), File.ReadAllText(first));
            using var imported = JsonDocument.Parse(File.ReadAllText(first));
            Assert.IsFalse(imported.RootElement.GetProperty("definitions").TryGetProperty("UnusedDefinition", out _));
            Assert.AreEqual(51, imported.RootElement.GetProperty("methods").GetArrayLength());
            Assert.IsTrue(imported.RootElement.GetProperty("methods").EnumerateArray().Any(method => method.GetProperty("method").GetString() == "thread/list"));
        }
        finally { Directory.Delete(path, recursive: true); }
    }

    [TestMethod]
    public void Generator_RejectsUnresolvedReferencesAndUnreviewedUnions()
    {
        var path = Path.Combine(Path.GetTempPath(), "codealta-codex-invalid-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        try
        {
            var schema = Path.Combine(path, "schema.json");
            File.WriteAllText(schema, """{"codexVersion":"test","methods":[],"definitions":{"Test":{"type":"object","properties":{"value":{"$ref":"#/definitions/Missing"}}}}}""");
            Assert.ThrowsExactly<InvalidOperationException>(() => ProtocolGenerator.Generate(schema, Path.Combine(path, "generated")));
            File.WriteAllText(schema, """{"codexVersion":"test","methods":[],"definitions":{"NewUnion":{"oneOf":[{"type":"string"},{"type":"integer"}]}}}""");
            Assert.ThrowsExactly<NotSupportedException>(() => ProtocolGenerator.Generate(schema, Path.Combine(path, "generated")));
        }
        finally { Directory.Delete(path, recursive: true); }
    }

    [TestMethod]
    [DataRow("\"string\"", false)]
    [DataRow("[\"string\",\"null\"]", true)]
    public void Generator_RejectsChangesToPresenceSensitiveFields(string type, bool required)
    {
        var path = Path.Combine(Path.GetTempPath(), "codealta-codex-presence-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        try
        {
            var definition = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject { ["serviceTier"] = new JsonObject { ["type"] = JsonNode.Parse(type) } }
            };
            if (required) definition["required"] = new JsonArray("serviceTier");
            var schema = Path.Combine(path, "schema.json");
            File.WriteAllText(schema, new JsonObject
            {
                ["codexVersion"] = "test", ["methods"] = new JsonArray(),
                ["definitions"] = new JsonObject { ["ThreadStartParams"] = definition }
            }.ToJsonString());
            Assert.ThrowsExactly<InvalidOperationException>(() => ProtocolGenerator.Generate(schema, Path.Combine(path, "generated")));
        }
        finally { Directory.Delete(path, recursive: true); }
    }

    [TestMethod]
    public void PolymorphicInputsAndItems_RoundTrip_WithOutOfOrderDiscriminator()
    {
        var input = Deserialize<UserInput>("""{"text":"hello","type":"text"}""");
        Assert.IsInstanceOfType<UserInput.TextUserInput>(input);
        Assert.AreEqual("hello", ((UserInput.TextUserInput)input).Text);
        using var serialized = JsonDocument.Parse(Serialize(input));
        Assert.AreEqual("text", serialized.RootElement.GetProperty("type").GetString());
        Assert.AreEqual("hello", serialized.RootElement.GetProperty("text").GetString());
        var item = Deserialize<ThreadItem>("""{"text":"answer","id":"item","type":"agentMessage"}""");
        Assert.IsInstanceOfType<ThreadItem.AgentMessageThreadItem>(item);
        Assert.AreEqual("answer", ((ThreadItem.AgentMessageThreadItem)item).Text);
        var copy = (ThreadItem.AgentMessageThreadItem)Deserialize<ThreadItem>(Serialize(item));
        Assert.AreEqual("item", copy.Id);
        Assert.AreEqual("answer", copy.Text);
        Assert.ThrowsExactly<JsonException>(() => Deserialize<UserInput>("""{"type":"unrecognized"}"""));
        Assert.ThrowsExactly<JsonException>(() => Deserialize<UserInput>("""{"type":"text"}"""));
    }

    [TestMethod]
    public void ApprovalUnion_PreservesStringAndObjectWireShapes()
    {
        Assert.AreEqual("\"never\"", Serialize(AskForApproval.Never));
        Assert.AreEqual("\"accept\"", Serialize(CommandExecutionApprovalDecision.Accept));
        const string amendment = """{"acceptWithExecpolicyAmendment":{"execpolicy_amendment":["git","status"]}}""";
        var decision = Deserialize<CommandExecutionApprovalDecision>(amendment);
        Assert.AreEqual(amendment, Serialize(decision));
        Assert.AreEqual("git", decision.Value.GetProperty("acceptWithExecpolicyAmendment").GetProperty("execpolicy_amendment")[0].GetString());
        Assert.AreEqual("\"acceptForSession\"", Serialize(FileChangeApprovalDecision.AcceptForSession));
    }

    [TestMethod]
    public void ElicitationUnion_RetainsSharedFields_AndVariantFields()
    {
        const string json = """{"serverName":"mcp","threadId":"thread","turnId":null,"mode":"url","elicitationId":"id","message":"approve","url":"https://example.com"}""";
        var parameters = Deserialize<McpServerElicitationRequestParams>(json);
        Assert.AreEqual("mcp", parameters.ServerName);
        using var result = JsonDocument.Parse(Serialize(parameters));
        Assert.AreEqual("url", result.RootElement.GetProperty("mode").GetString());
        Assert.AreEqual("thread", result.RootElement.GetProperty("threadId").GetString());
        Assert.AreEqual("https://example.com", result.RootElement.GetProperty("url").GetString());
    }

    [TestMethod]
    public void OpenObjectContracts_RetainExtensionData()
    {
        var extra = Deserialize<ThreadExtra>("""{"future":{"value":42}}""");
        Assert.AreEqual(42, extra.ExtensionData!["future"].GetProperty("value").GetInt32());
        Assert.AreEqual("{\"future\":{\"value\":42}}", Serialize(extra));
    }

    [TestMethod]
    public void RequiredNullableFields_AreSerializedWhileAbsentOptionalFieldsAreOmitted()
    {
        var thread = new CodeAlta.Codex.Thread
        {
            Id = "thread", SessionId = "session", CliVersion = "0.162.1", CreatedAt = 100, UpdatedAt = 101,
            Cwd = "/workspace", Ephemeral = true, ModelProvider = "openai", Preview = "", ProjectId = null,
            Source = SessionSource.AppServer, Status = new ThreadStatus.IdleThreadStatus(), Turns = []
        };
        using var serialized = JsonDocument.Parse(Serialize(thread));
        Assert.IsTrue(serialized.RootElement.TryGetProperty("projectId", out var projectId));
        Assert.AreEqual(JsonValueKind.Null, projectId.ValueKind);
        Assert.IsFalse(serialized.RootElement.TryGetProperty("name", out _));
        var copy = Deserialize<CodeAlta.Codex.Thread>(serialized.RootElement.GetRawText());
        Assert.AreEqual(thread.Id, copy.Id);
        Assert.IsNull(copy.ProjectId);
    }

    [TestMethod]
    [DataRow("thread/start")]
    [DataRow("thread/resume")]
    [DataRow("turn/start")]
    public void ServiceTierOverrides_PreserveOmissionValueAndExplicitNull(string method)
    {
        foreach (var state in new[] { "omitted", "value", "null" })
        {
            var json = JsonNode.Parse(method switch
            {
                "thread/start" => "{}",
                "thread/resume" => """{"threadId":"thread"}""",
                _ => """{"threadId":"thread","input":[]}"""
            })!;
            if (state != "omitted") json["serviceTier"] = state == "null" ? null : JsonValue.Create("fast");
            var serialized = method switch
            {
                "thread/start" => Serialize(Deserialize<ThreadStartParams>(json.ToJsonString())),
                "thread/resume" => Serialize(Deserialize<ThreadResumeParams>(json.ToJsonString())),
                _ => Serialize(Deserialize<TurnStartParams>(json.ToJsonString()))
            };
            using var document = JsonDocument.Parse(serialized);
            var copy = method switch
            {
                "thread/start" => Deserialize<ThreadStartParams>(serialized).ServiceTier,
                "thread/resume" => Deserialize<ThreadResumeParams>(serialized).ServiceTier,
                _ => Deserialize<TurnStartParams>(serialized).ServiceTier
            };
            Assert.AreEqual(state != "omitted", copy.IsSpecified);
            Assert.AreEqual(state == "value" ? "fast" : null, copy.Value);
            var present = document.RootElement.TryGetProperty("serviceTier", out var tier);
            Assert.AreEqual(state != "omitted", present, $"{method}: {state}");
            if (state == "null") Assert.AreEqual(JsonValueKind.Null, tier.ValueKind);
            if (state == "value") Assert.AreEqual("fast", tier.GetString());
            if (method != "thread/start") Assert.AreEqual("thread", document.RootElement.GetProperty("threadId").GetString());
            if (method == "turn/start") Assert.AreEqual(0, document.RootElement.GetProperty("input").GetArrayLength());
        }
    }

    [TestMethod]
    [DataRow("thread/start")]
    [DataRow("thread/resume")]
    [DataRow("turn/start")]
    public void ServiceTierOverrides_ConstructedValuesPreserveThreeStates(string method)
    {
        foreach (var (value, expectedPresence, expectedText) in new[]
        {
            (default(CodexOptionalString), false, (string?)null),
            (new CodexOptionalString("fast"), true, "fast"),
            (new CodexOptionalString(null), true, null)
        })
        {
            var serialized = method switch
            {
                "thread/start" => Serialize(new ThreadStartParams { ServiceTier = value }),
                "thread/resume" => Serialize(new ThreadResumeParams { ThreadId = "thread", ServiceTier = value }),
                _ => Serialize(new TurnStartParams { ThreadId = "thread", Input = [], ServiceTier = value })
            };
            using var document = JsonDocument.Parse(serialized);
            var present = document.RootElement.TryGetProperty("serviceTier", out var tier);
            Assert.AreEqual(expectedPresence, present);
            if (present) Assert.AreEqual(expectedText, tier.GetString());
        }
    }

    [TestMethod]
    [DataRow("true")]
    [DataRow("42")]
    [DataRow("[]")]
    [DataRow("{}")]
    public void OptionalStrings_RejectNonStringValues(string json)
        => Assert.ThrowsExactly<JsonException>(() => Deserialize<CodexOptionalString>(json));

    [TestMethod]
    public void OptionalStrings_RejectUnspecifiedStandaloneValues()
        => Assert.ThrowsExactly<JsonException>(() => Serialize(default(CodexOptionalString)));

    [TestMethod]
    public void RequestIds_PreserveWireType_AndRejectInvalidTokens()
    {
        Assert.AreEqual("9", Serialize(new CodexRequestId(9)));
        Assert.AreEqual("\"9\"", Serialize(new CodexRequestId("9")));
        Assert.AreNotEqual(Deserialize<CodexRequestId>("9"), Deserialize<CodexRequestId>("\"9\""));
        Assert.ThrowsExactly<JsonException>(() => Deserialize<CodexRequestId>("null"));
        Assert.ThrowsExactly<JsonException>(() => Deserialize<CodexRequestId>("1.5"));
        Assert.ThrowsExactly<JsonException>(() => Deserialize<CodexRequestId>("9223372036854775808"));
    }

    [TestMethod]
    [DataRow("\"opaque-cursor\"")]
    [DataRow("{\"type\":\"item\",\"itemId\":\"item-1\"}")]
    public void HistoryItemCursors_PreserveOpaqueAndAnchorWireShapes(string json)
    {
        var cursor = Deserialize<ThreadItemsListCursor>(json);
        Assert.IsTrue(JsonElement.DeepEquals(JsonDocument.Parse(json).RootElement, JsonDocument.Parse(Serialize(cursor)).RootElement));
        var request = new ThreadItemsListParams { ThreadId = "thread", TurnId = "turn", Cursor = cursor };
        Assert.IsTrue(JsonElement.DeepEquals(JsonDocument.Parse(json).RootElement, JsonDocument.Parse(Serialize(request)).RootElement.GetProperty("cursor")));
    }

    private static T Deserialize<T>(string json) => JsonSerializer.Deserialize(json, Info<T>())!;
    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Info<T>());
    private static JsonTypeInfo<T> Info<T>() => (JsonTypeInfo<T>)CodexJsonSerializerContext.Default.GetTypeInfo(typeof(T))!;
}
