using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using CodeAlta.CodexAppServer;
using CodeAlta.CodexAppServer.Protocol;

namespace CodeAlta.Tests;

[TestClass]
public sealed class CodexAppServerProtocolTests
{
    [TestMethod]
    public void Notification_WithAnItemKindThisVersionDoesNotKnow_ReadsAsTheBaseType()
    {
        var parameters = Parse("""{"item":{"type":"holographicCall","id":"i1","glow":true},"threadId":"t","turnId":"u","completedAtMs":5}""");

        var notification = (ItemCompletedNotification)CodexMethods.ParseNotification(CodexMethods.ItemCompleted, parameters)!;

        Assert.AreEqual(typeof(ThreadItem), notification.Item.GetType());
        Assert.AreEqual("u", notification.TurnId);
    }

    [TestMethod]
    public void Notification_WithAnEnumValueThisVersionDoesNotKnow_ReadsAsUnrecognized()
    {
        var parameters = Parse("""
            {"threadId":"t","turnId":"u","startedAtMs":1,"item":{"id":"c1","command":"ls","commandActions":[],"cwd":"/w","source":"agent","status":"paused","type":"commandExecution"}}
            """);

        var notification = (ItemStartedNotification)CodexMethods.ParseNotification(CodexMethods.ItemStarted, parameters)!;

        // The kind comes after the other properties: the server may write them in any order.
        var command = (ThreadItem.CommandExecutionThreadItem)notification.Item;
        Assert.AreEqual(CommandExecutionStatus.UnrecognizedValue, command.Status);
        Assert.AreEqual(CommandExecutionSource.Agent, command.Source);
        Assert.AreEqual("ls", command.Command);
    }

    [TestMethod]
    public void Notification_OfAMethodCodeAltaDoesNotUse_IsNull()
        => Assert.IsNull(CodexMethods.ParseNotification("thread/realtime/started", Parse("{}")));

    [TestMethod]
    public void ThreadStartParams_WritesTheConfigAndLeavesOutWhatIsNotSet()
    {
        var parameters = new ThreadStartParams
        {
            Cwd = "/work",
            ApprovalPolicy = new AskForApproval.Never(),
            Sandbox = SandboxMode.DangerFullAccess,
            DeveloperInstructions = "# CodeAlta",
            Config = new Dictionary<string, JsonElement> { ["web_search"] = JsonSerializer.SerializeToElement("live", CodexProtocolJsonContext.Default.String) },
        };

        var json = JsonNode.Parse(JsonSerializer.Serialize(parameters, CodexProtocolJsonContext.Default.ThreadStartParams))!.AsObject();

        Assert.AreEqual("never", json["approvalPolicy"]!.GetValue<string>());
        Assert.AreEqual("danger-full-access", json["sandbox"]!.GetValue<string>());
        Assert.AreEqual("live", json["config"]!["web_search"]!.GetValue<string>());
        Assert.IsFalse(json.ContainsKey("baseInstructions"), "CodeAlta adds to the prompt of Codex and never replaces it.");
        Assert.IsFalse(json.ContainsKey("model"));
        Assert.IsFalse(json.ContainsKey("dynamicTools"));
    }

    [TestMethod]
    public void ProtocolUnions_RetainSharedAndVariantFieldsWithLateDiscriminators()
    {
        var context = CodexProtocolJsonContext.Default;
        RoundTrip("""{"text":"hello","type":"text"}""", context.UserInput);
        RoundTrip("""{"text":"answer","id":"item","type":"agentMessage"}""", context.ThreadItem);
        RoundTrip("""{"serverName":"mcp","threadId":"thread","turnId":"turn","mode":"url","elicitationId":"id","message":"approve","url":"https://example.com"}""",
            context.McpServerElicitationRequestParams);
        RoundTrip("\"accept\"", context.CommandExecutionApprovalDecision);
        RoundTrip("""{"acceptWithExecpolicyAmendment":{"execpolicy_amendment":["git","status"]}}""", context.CommandExecutionApprovalDecision);

        static void RoundTrip<T>(string json, JsonTypeInfo<T> info)
        {
            var value = JsonSerializer.Deserialize(json, info)!;
            Assert.IsTrue(JsonElement.DeepEquals(Parse(json), JsonSerializer.SerializeToElement(value, info)), json);
        }
    }

    [TestMethod]
    [DataRow("thread/start")]
    [DataRow("thread/resume")]
    [DataRow("turn/start")]
    public void ServiceTierOverrides_RoundTripOmissionExplicitNullAndValue(string method)
    {
        var context = CodexProtocolJsonContext.Default;
        string? inherited = null;
        CodexOptionalString[] tiers = [default, inherited, new(null), "priority"];
        foreach (var tier in tiers)
        {
            var json = method switch
            {
                "thread/start" => JsonSerializer.SerializeToElement(new ThreadStartParams { ServiceTier = tier }, context.ThreadStartParams),
                "thread/resume" => JsonSerializer.SerializeToElement(new ThreadResumeParams { ThreadId = "thread", ServiceTier = tier }, context.ThreadResumeParams),
                _ => JsonSerializer.SerializeToElement(new TurnStartParams { ThreadId = "thread", Input = [], ServiceTier = tier }, context.TurnStartParams),
            };
            Assert.AreEqual(tier.IsSpecified, json.TryGetProperty("serviceTier", out var value));
            if (tier.IsSpecified) Assert.AreEqual(tier.Value, value.GetString());
            Assert.IsFalse(json.TryGetProperty("serviceTierForTurn", out _));
            var copy = method switch
            {
                "thread/start" => json.Deserialize(context.ThreadStartParams)!.ServiceTier,
                "thread/resume" => json.Deserialize(context.ThreadResumeParams)!.ServiceTier,
                _ => json.Deserialize(context.TurnStartParams)!.ServiceTier,
            };
            Assert.AreEqual(tier, copy);
        }
        Assert.IsFalse(tiers[1].IsSpecified, "An ordinary nullable string assignment must still omit the override.");
    }

    [TestMethod]
    [DataRow("true")]
    [DataRow("42")]
    [DataRow("[]")]
    [DataRow("{}")]
    public void ServiceTierOverrides_RejectInvalidTokens(string json)
        => Assert.ThrowsExactly<JsonException>(() => JsonSerializer.Deserialize($$"""{"serviceTier":{{json}}}""", CodexProtocolJsonContext.Default.ThreadStartParams));

    [TestMethod]
    public void ServiceTierOverrides_RejectUnspecifiedStandaloneValues()
        => Assert.ThrowsExactly<JsonException>(() => JsonSerializer.Serialize(default(CodexOptionalString), CodexProtocolJsonContext.Default.CodexOptionalString));

    [TestMethod]
    public void Thread_RetainsOpenExtensionDataAndRequiredNullableProjectId()
    {
        var info = CodexProtocolJsonContext.Default.Thread;
        var thread = JsonSerializer.Deserialize("""
            {"id":"thread","sessionId":"session","cliVersion":"test","createdAt":100,"updatedAt":101,
             "cwd":"/work","ephemeral":false,"modelProvider":"openai","preview":"","projectId":null,
             "source":"appServer","status":{"type":"idle"},"turns":[],"extra":{"future":{"value":42}}}
            """, info)!;
        Assert.AreEqual(42, thread.Extra!.ExtensionData!["future"].GetProperty("value").GetInt32());
        var serialized = JsonSerializer.SerializeToElement(thread, info);
        Assert.AreEqual(JsonValueKind.Null, serialized.GetProperty("projectId").ValueKind);
        Assert.IsFalse(serialized.TryGetProperty("name", out _));
        Assert.IsTrue(JsonElement.DeepEquals(Parse("""{"future":{"value":42}}"""), serialized.GetProperty("extra")));
    }

    [TestMethod]
    [DataRow("\"opaque-cursor\"")]
    [DataRow("{\"type\":\"item\",\"itemId\":\"item-1\"}")]
    public void HistoryItemCursors_RetainOpaqueAndAnchorWireShapes(string json)
    {
        var context = CodexProtocolJsonContext.Default;
        var cursor = JsonSerializer.Deserialize(json, context.ThreadItemsListCursor);
        var request = new ThreadItemsListParams { ThreadId = "thread", TurnId = "turn", Cursor = cursor };
        var serialized = JsonSerializer.SerializeToElement(request, context.ThreadItemsListParams);
        Assert.IsTrue(JsonElement.DeepEquals(Parse(json), serialized.GetProperty("cursor")));
    }

    [TestMethod]
    public void CommandApprovals_ExposeRequestedGrantsAndAllowedDecisions()
    {
        var parameters = Parse("""
            {
                "threadId":"t","turnId":"u","itemId":"i","startedAtMs":1,
                "additionalPermissions":{"network":{"enabled":true}},
                "availableDecisions":["accept","cancel"]
            }
            """);
        var approval = (CommandExecutionRequestApprovalParams)CodexMethods.ParseServerRequest(CodexMethods.ItemCommandExecutionRequestApproval, parameters)!;
        Assert.AreEqual(true, approval.AdditionalPermissions?.Network?.Enabled);
        Assert.IsInstanceOfType<CommandExecutionApprovalDecision.Accept>(approval.AvailableDecisions![0]);
        Assert.IsInstanceOfType<CommandExecutionApprovalDecision.Cancel>(approval.AvailableDecisions[1]);
    }

    [TestMethod]
    public async Task DynamicTools_RegisterTheNamespaceAndReplyWithContentItems()
    {
        var start = new ThreadStartParams
        {
            DynamicTools =
            [
                new DynamicToolSpec.NamespaceDynamicToolSpec
                {
                    Name = "codealta",
                    Description = "CodeAlta tools",
                    Tools = [new DynamicToolNamespaceTool { Type = "function", Name = "alta", Description = "Run a script", InputSchema = Parse("""{"type":"object"}""") }],
                },
            ],
        };
        var registration = JsonSerializer.SerializeToElement(start, CodexProtocolJsonContext.Default.ThreadStartParams).GetProperty("dynamicTools")[0];
        Assert.AreEqual("namespace", registration.GetProperty("type").GetString());
        Assert.AreEqual("function", registration.GetProperty("tools")[0].GetProperty("type").GetString());

        await using var peer = new RawPeer();
        var received = new TaskCompletionSource<CodexServerMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = await peer.ConnectAsync(message => received.TrySetResult(message));
        await peer.WriteAsync("""
            {"id":42,"method":"item/tool/call","params":{"threadId":"t","turnId":"u","callId":"c","namespace":"codealta","tool":"alta","arguments":{"script":"1+1"}}}
            """);
        var message = await received.Task.WithinAsync(TestTime.Seconds(10));
        var call = (DynamicToolCallParams)CodexMethods.ParseServerRequest(message.Method, message.Params)!;
        Assert.AreEqual("codealta", call.Namespace);
        Assert.AreEqual("1+1", call.Arguments.GetProperty("script").GetString());
        await client.RespondAsync(message.RequestId!.Value, new DynamicToolCallContentItems
        {
            Success = true,
            ContentItems = [new DynamicToolCallOutputContentItem.InputTextDynamicToolCallOutputContentItem { Text = "2" }],
        }, CodexProtocolJsonContext.Default.DynamicToolCallContentItems);
        var answer = await peer.ReadAsync();
        Assert.AreEqual(42, answer["id"]!.GetValue<int>());
        Assert.AreEqual("inputText", answer["result"]!["contentItems"]![0]!["type"]!.GetValue<string>());
        Assert.AreEqual("2", answer["result"]!["contentItems"]![0]!["text"]!.GetValue<string>());
    }

    [TestMethod]
    public async Task History_PreservesTheCursorAndTypedItemsForChildThreads()
    {
        await using var peer = new RawPeer();
        await using var client = await peer.ConnectAsync();
        var listing = client.ThreadListAsync(new ThreadListParams { AncestorThreadId = "root" });
        var request = await peer.ReadAsync();
        Assert.AreEqual("root", request["params"]!["ancestorThreadId"]!.GetValue<string>());
        await peer.WriteAsync($$$"""{"id":{{{request["id"]}}},"result":{"data":[{"id":"child","parentThreadId":"root","canAcceptDirectInput":false}]}}""");
        var child = (await listing).Data.Single();
        Assert.AreEqual(false, child.CanAcceptDirectInput);

        var reading = client.ThreadItemsListAsync(new ThreadItemsListParams
        {
            ThreadId = child.Id,
            Cursor = new ThreadItemsListCursor.StringValue { Value = "page-2" },
        });
        request = await peer.ReadAsync();
        Assert.AreEqual("thread/items/list", request["method"]!.GetValue<string>());
        Assert.AreEqual("page-2", request["params"]!["cursor"]!.GetValue<string>());
        await peer.WriteAsync($$$$"""
            {"id":{{{{request["id"]}}}},"result":{"nextCursor":"page-3","data":[{"turnId":"turn","item":{"type":"userMessage","id":"i","clientId":"sent","content":[]}}]}}
            """);
        var page = await reading;
        Assert.AreEqual("page-3", page.NextCursor);
        Assert.AreEqual("sent", ((ThreadItem.UserMessageThreadItem)page.Data.Single().Item).ClientId);
    }

    [TestMethod]
    public async Task BackgroundTerminals_TargetTheListedProcessInItsThread()
    {
        await using var peer = new RawPeer();
        await using var client = await peer.ConnectAsync();
        var listing = client.ThreadBackgroundTerminalsListAsync(new ThreadBackgroundTerminalsListParams { ThreadId = "t" });
        var request = await peer.ReadAsync();
        Assert.AreEqual("thread/backgroundTerminals/list", request["method"]!.GetValue<string>());
        await peer.WriteAsync($$$"""
            {"id":{{{request["id"]}}},"result":{"data":[{"itemId":"i","processId":"p","cwd":"/work","command":"build"}]}}
            """);
        var process = (await listing).Data.Single();
        var stopping = client.ThreadBackgroundTerminalsTerminateAsync(new ThreadBackgroundTerminalsTerminateParams { ThreadId = "t", ProcessId = process.ProcessId });
        request = await peer.ReadAsync();
        Assert.AreEqual("thread/backgroundTerminals/terminate", request["method"]!.GetValue<string>());
        Assert.AreEqual("t", request["params"]!["threadId"]!.GetValue<string>());
        Assert.AreEqual("p", request["params"]!["processId"]!.GetValue<string>());
        await peer.WriteAsync($$$"""{"id":{{{request["id"]}}},"result":{"terminated":true}}""");
        Assert.IsTrue((await stopping).Terminated);
    }

    [TestMethod]
    public async Task Client_InitializesThenAnswersRequestsByIdentifier()
    {
        await using var peer = new RawPeer();
        var connecting = CodexAppServerClient.ConnectAsync(peer.Process, new InitializeParams { ClientInfo = new ClientInfo { Name = "codealta", Version = "1" } },
            messageHandler: null, TimeSpan.FromSeconds(10));
        var initialize = await peer.ReadAsync();
        Assert.AreEqual("initialize", initialize["method"]!.GetValue<string>());
        Assert.IsNull(initialize["jsonrpc"], "The protocol omits the jsonrpc member.");
        Assert.AreEqual("codealta", initialize["params"]!["clientInfo"]!["name"]!.GetValue<string>());
        await peer.WriteAsync($$$"""{"id":{{{initialize["id"]}}},"result":{"codexHome":"/h","platformFamily":"unix","platformOs":"macos","userAgent":"codealta/0.165.0 (Mac OS)"}}""");
        await using var client = await connecting;
        Assert.AreEqual("initialized", (await peer.ReadAsync())["method"]!.GetValue<string>());
        Assert.AreEqual("0.165.0", CodexAppServerCommand.VersionFromUserAgent(client.InitializeResponse.UserAgent));

        var reading = client.AccountReadAsync(new GetAccountParams { RefreshToken = false });
        var request = await peer.ReadAsync();
        await peer.WriteAsync($$$$"""{"id":{{{{request["id"]}}}},"result":{"requiresOpenaiAuth":true,"account":{"type":"chatgpt","email":"a@b.c","planType":"business"}}}""");
        var account = await reading;

        Assert.AreEqual(PlanType.Business, ((Account.ChatgptAccount)account.Account!).PlanType);
    }

    [TestMethod]
    public async Task Client_GivesAnErrorAnswerAsAnException()
    {
        await using var peer = new RawPeer();
        await using var client = await peer.ConnectAsync();

        var starting = client.ThreadStartAsync(new ThreadStartParams());
        var request = await peer.ReadAsync();
        await peer.WriteAsync($$$"""{"id":{{{request["id"]}}},"error":{"code":-32600,"message":"failed to load configuration"}}""");

        var exception = await Assert.ThrowsExactlyAsync<CodexJsonRpcException>(() => starting);
        Assert.AreEqual("thread/start", exception.Method);
        Assert.AreEqual(-32600, exception.Code);
        Assert.AreEqual("failed to load configuration", exception.Message);
    }

    [TestMethod]
    public async Task Client_GivesRequestsOfTheServerToItsHandlerAndAnswersThem()
    {
        await using var peer = new RawPeer();
        var received = new TaskCompletionSource<CodexServerMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = await peer.ConnectAsync(message => received.TrySetResult(message));

        await peer.WriteAsync("""{"id":"r-1","method":"item/fileChange/requestApproval","params":{"itemId":"p","threadId":"t","turnId":"u","startedAtMs":1,"reason":"edit"}}""");
        var message = await received.Task.WithinAsync(TestTime.Seconds(10));
        var approval = (FileChangeRequestApprovalParams)CodexMethods.ParseServerRequest(message.Method, message.Params)!;
        Assert.AreEqual("edit", approval.Reason);
        await client.RespondAsync(message.RequestId!.Value, new FileChangeRequestApprovalResponse { Decision = FileChangeApprovalDecision.Decline },
            CodexProtocolJsonContext.Default.FileChangeRequestApprovalResponse);

        var answer = await peer.ReadAsync();
        Assert.AreEqual("r-1", answer["id"]!.GetValue<string>());
        Assert.AreEqual("decline", answer["result"]!["decision"]!.GetValue<string>());
    }

    [TestMethod]
    public async Task Client_FailsWhatWaitsWhenTheServerStops()
    {
        await using var peer = new RawPeer();
        await using var client = await peer.ConnectAsync();
        var waiting = client.ModelListAsync(new ModelListParams());
        _ = await peer.ReadAsync();

        await peer.ExitAsync(3, "fatal: config is invalid");

        var exception = await Assert.ThrowsExactlyAsync<CodexConnectionClosedException>(() => waiting);
        StringAssert.Contains(exception.Message, "exited with code 3");
        StringAssert.Contains(exception.Message, "fatal: config is invalid");
        Assert.IsTrue(client.IsClosed);
    }

    [TestMethod]
    public void Command_TellsTheStandaloneServerFromTheCli()
    {
        using var temp = TestTempDirectory.Create();
        var suffix = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
        var standalone = Path.Combine(temp.Path, "codex-app-server" + suffix);
        var cli = Path.Combine(temp.Path, "codex" + suffix);
        File.WriteAllText(standalone, string.Empty);
        File.WriteAllText(cli, string.Empty);

        CollectionAssert.AreEqual(new[] { "--session-source", "codealta" }, CodexAppServerCommand.FromUserCommand(standalone)!.StartArguments.ToArray());
        CollectionAssert.AreEqual(new[] { "app-server" }, CodexAppServerCommand.FromUserCommand(cli)!.StartArguments.ToArray());
        Assert.IsNull(CodexAppServerCommand.FromUserCommand(Path.Combine(temp.Path, "missing" + suffix)));
    }

    [TestMethod]
    public void Home_IsOnePerProviderUnderThePluginData()
    {
        var root = Path.Combine(Path.GetTempPath(), "alta");

        Assert.AreEqual(Path.GetFullPath(Path.Combine(root, "plugin-data", "codex-cli", "codex-work")), CodexAppServerHome.GetDefault(root, "codex-work"));
        Assert.AreEqual(Path.GetFullPath(Path.Combine(root, "plugin-data", "codex-cli", "a_b")), CodexAppServerHome.GetDefault(root, "a/b"));
        Assert.AreEqual(Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex-work")),
            CodexAppServerHome.Resolve("~/.codex-work", root, "x"));
    }

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();

    /// <summary>The other end of a client: reads what it sends and writes what a server would, line by line.</summary>
    private sealed class RawPeer : IAsyncDisposable
    {
        private readonly Pipe _toClient = new();
        private readonly Pipe _toServer = new();
        private readonly Pipe _errors = new();
        private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly StreamReader _reader;

        public RawPeer()
        {
            Process = new CodexAppServerProcess("fake", _toClient.Reader.AsStream(), _toServer.Writer.AsStream(), _errors.Reader.AsStream(), _exited.Task,
                () =>
                {
                    _exited.TrySetResult(0);
                    _toClient.Writer.Complete();
                    _errors.Writer.Complete();
                    return ValueTask.CompletedTask;
                });
            _reader = new StreamReader(_toServer.Reader.AsStream(), Encoding.UTF8);
        }

        public CodexAppServerProcess Process { get; }

        public async Task<CodexAppServerClient> ConnectAsync(Action<CodexServerMessage>? handler = null)
        {
            var connecting = CodexAppServerClient.ConnectAsync(Process, new InitializeParams { ClientInfo = new ClientInfo { Name = "codealta", Version = "1" } }, handler, TimeSpan.FromSeconds(10));
            var initialize = await ReadAsync();
            await WriteAsync($$$"""{"id":{{{initialize["id"]}}},"result":{"codexHome":"/h","platformFamily":"unix","platformOs":"macos","userAgent":"codealta/0.165.0"}}""");
            var client = await connecting;
            _ = await ReadAsync();
            return client;
        }

        public async Task<JsonNode> ReadAsync()
        {
            var line = await _reader.ReadLineAsync().WithinAsync(TestTime.Seconds(10));
            return JsonNode.Parse(line!)!;
        }

        public async Task WriteAsync(string line)
        {
            await _toClient.Writer.WriteAsync(Encoding.UTF8.GetBytes(line.ReplaceLineEndings(string.Empty) + "\n"));
        }

        public async Task ExitAsync(int code, string error)
        {
            await _errors.Writer.WriteAsync(Encoding.UTF8.GetBytes(error + "\n"));
            await _errors.Writer.CompleteAsync();
            _exited.TrySetResult(code);
            await _toClient.Writer.CompleteAsync();
        }

        public ValueTask DisposeAsync()
        {
            _exited.TrySetResult(0);
            _toClient.Writer.Complete();
            return ValueTask.CompletedTask;
        }
    }
}
