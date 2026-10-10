using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Agent.Runtime;
using SkiaSharp;

namespace CodeAlta.Agent.Codex.Tests;

[TestClass]
public sealed class CodexBridgeTests
{
    [TestMethod]
    public async Task ActivatedAndReplacedTools_AreResolvedDuringTheSameNativeTurn()
    {
        AgentRunTools? liveTools = null;
        var replies = new List<JsonElement>();
        var oldExecutions = 0;
        var newExecutions = 0;
        var updated = Tool("activated", (invocation, _) =>
        {
            Assert.AreSame(liveTools, invocation.RunTools);
            Interlocked.Increment(ref newExecutions);
            return Task.FromResult(Result("new version"));
        });
        var activation = Tool("alta", (invocation, _) =>
        {
            liveTools = invocation.RunTools;
            Assert.IsNotNull(liveTools);
            liveTools.Set([updated]);
            liveTools.Add([Tool("added", (call, _) =>
            {
                Assert.AreSame(liveTools, call.RunTools);
                return Task.FromResult(Result("added during turn"));
            })]);
            return Task.FromResult(Result("activated"));
        });
        await using var fixture = new BridgeFixture([activation, Tool("activated", (_, _) => { Interlocked.Increment(ref oldExecutions); return Task.FromResult(Result("old version")); })]);
        fixture.Factory.Configure = server => server.OnTurn = async (fake, _, turn) =>
        {
            replies.Add(await fake.ToolAsync("activate", "activate", turn, "alta", new JsonObject { ["args"] = new JsonArray("mcp", "activate", "test") }));
            replies.Add(await fake.ToolAsync("discover", "discover", turn, "list_tools", new JsonObject { ["prefix"] = "add" }));
            replies.Add(await fake.ToolAsync("replace", "replace", turn, "call_tool", Call("activated")));
            replies.Add(await fake.ToolAsync("new", "new", turn, "call_tool", Call("added")));
            await fake.TextTurnAsync(turn, "done");
        };

        await fixture.RunAsync();

        Assert.AreEqual(0, oldExecutions);
        Assert.AreEqual(1, newExecutions);
        Assert.AreEqual("new version", Output(replies[2]));
        Assert.AreEqual("added during turn", Output(replies[3]));
        StringAssert.Contains(Output(replies[1]), "added");
        Assert.IsFalse(Output(replies[1]).Contains("activated", StringComparison.Ordinal));
        Assert.AreEqual(1, fixture.Factory.Connections.Count);
        Assert.AreEqual(1, fixture.Factory.Connections[0].Requests("turn/start").Length);
        var specs = fixture.Factory.Connections[0].Requests("thread/start").Single().GetProperty("params").GetProperty("dynamicTools").GetRawText();
        StringAssert.Contains(specs, "codealta");
        StringAssert.Contains(specs, "list_tools");
        StringAssert.Contains(specs, "call_tool");
    }

    [TestMethod]
    public async Task DuplicateNativeCall_ExecutesOnceAndReturnsTheObservedResult()
    {
        var executions = 0;
        var replies = new List<JsonElement>();
        await using var fixture = new BridgeFixture([Tool("count", (_, _) => { Interlocked.Increment(ref executions); return Task.FromResult(Result("observed once")); })]);
        fixture.Factory.Configure = server => server.OnTurn = async (fake, _, turn) =>
        {
            replies.Add(await fake.ToolAsync("rpc-first", "same-call", turn, "call_tool", Call("count")));
            replies.Add(await fake.ToolAsync("rpc-second", "same-call", turn, "call_tool", Call("count")));
            await fake.TextTurnAsync(turn, "done");
        };

        await fixture.RunAsync();

        Assert.AreEqual(1, executions);
        Assert.AreEqual("observed once", Output(replies[0]));
        Assert.AreEqual("observed once", Output(replies[1]));
        var history = await fixture.Session!.GetHistoryAsync();
        Assert.AreEqual(1, history.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.toolMessage"));
    }

    [TestMethod]
    public async Task CoreBridge_JournalsIntentBeforeExecutionAndObservedResultBeforeNativeReply()
    {
        BridgeFixture? fixture = null;
        JsonElement? intent = null;
        JsonElement? atReply = null;
        IReadOnlyList<AgentEvent>? historyAtReply = null;
        var tool = Tool("persisted", async (_, _) =>
        {
            var state = await fixture!.Store.GetStateAsync(fixture.Session!.SessionId);
            intent = state!.ProviderState!.Value.GetProperty("Invocations").EnumerateArray().Single().Clone();
            Assert.IsFalse(intent.Value.TryGetProperty("Result", out _));
            Assert.AreEqual(0, fixture.Factory.Connections[0].Frames.Count(frame => !frame.TryGetProperty("method", out _)));
            return Result("durable observed result");
        });
        await using (fixture = new BridgeFixture([tool]))
        {
            fixture.Factory.Configure = server => server.OnTurn = async (fake, _, turn) =>
            {
                var reply = await fake.ToolAsync("persist", "persist", turn, "call_tool", Call("persisted"));
                Assert.AreEqual("durable observed result", Output(reply));
                var state = await fixture.Store.GetStateAsync(fixture.Session!.SessionId);
                atReply = state!.ProviderState!.Value.GetProperty("Invocations").EnumerateArray().Single().Clone();
                historyAtReply = await fixture.Store.ReadEventsAsync(fixture.Session.SessionId);
                await fake.TextTurnAsync(turn, "done");
            };

            await fixture.RunAsync();

            Assert.IsNotNull(intent);
            Assert.AreEqual("persisted", intent.Value.GetProperty("Name").GetString());
            Assert.AreEqual("thread-1", intent.Value.GetProperty("ThreadId").GetString());
            Assert.AreEqual("turn-1", intent.Value.GetProperty("TurnId").GetString());
            Assert.AreEqual("codex:thread-1:turn-1:persist", intent.Value.GetProperty("CallId").GetString());
            Assert.IsNotNull(atReply);
            Assert.IsTrue(atReply.Value.GetProperty("Result").GetProperty("Success").GetBoolean());
            Assert.AreEqual(1, historyAtReply!.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.toolMessage"));
            var raw = historyAtReply!.OfType<AgentRawEvent>().Single(item => item.BackendEventType == "local.toolMessage");
            StringAssert.Contains(raw.Raw.GetRawText(), "durable observed result");
        }
    }

    [TestMethod]
    public async Task ConcurrentDuplicateRequests_ShareOneExecutionAndDurableResult()
    {
        var executions = 0;
        JsonElement[] replies = [];
        await using var fixture = new BridgeFixture([Tool("count", async (_, token) =>
        {
            Interlocked.Increment(ref executions);
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            return Result("concurrent observed result");
        })]);
        fixture.Factory.Configure = server => server.OnTurn = async (fake, _, turn) =>
        {
            var first = fake.ToolAsync("concurrent-first", "concurrent", turn, "call_tool", Call("count"));
            var second = fake.ToolAsync("concurrent-second", "concurrent", turn, "call_tool", Call("count"));
            replies = await Task.WhenAll(first, second);
            await fake.TextTurnAsync(turn, "done");
        };

        await fixture.RunAsync();

        Assert.AreEqual(1, executions);
        Assert.AreEqual(2, replies.Length);
        Assert.IsTrue(replies.All(reply => Output(reply) == "concurrent observed result"));
        var state = await fixture.Store.GetStateAsync(fixture.Session!.SessionId);
        Assert.AreEqual(1, state!.ProviderState!.Value.GetProperty("Invocations").GetArrayLength());
    }

    [TestMethod]
    [DataRow("alta", "{\"args\":\"invalid\"}")]
    [DataRow("list_tools", "{\"prefix\":1}")]
    [DataRow("call_tool", "{\"name\":\"count\",\"arguments\":[]}")]
    [DataRow("unknown", "{}")]
    public async Task MalformedBridgeFunctions_RejectBeforeExecutingTools(string tool, string arguments)
    {
        var executions = 0;
        JsonElement reply = default;
        await using var fixture = new BridgeFixture([Tool("count", (_, _) => { executions++; return Task.FromResult(Result("must not run")); })]);
        fixture.Factory.Configure = server => server.OnTurn = async (fake, _, turn) =>
        {
            reply = await fake.ToolAsync("malformed", "malformed", turn, tool, JsonNode.Parse(arguments)!.AsObject());
            await fake.TextTurnAsync(turn, "done");
        };

        await fixture.RunAsync();

        Assert.AreEqual(0, executions);
        Assert.IsTrue(reply.TryGetProperty("error", out _) || !reply.GetProperty("result").GetProperty("success").GetBoolean());
    }

    [TestMethod]
    public async Task ToolFailure_IsObservedAndDuplicateDoesNotRetryExecution()
    {
        var executions = 0;
        var replies = new List<JsonElement>();
        await using var fixture = new BridgeFixture([Tool("fails", (_, _) => { Interlocked.Increment(ref executions); throw new InvalidOperationException("handler failed"); })]);
        fixture.Factory.Configure = server => server.OnTurn = async (fake, _, turn) =>
        {
            replies.Add(await fake.ToolAsync("first-failure", "failure", turn, "call_tool", Call("fails")));
            replies.Add(await fake.ToolAsync("second-failure", "failure", turn, "call_tool", Call("fails")));
            await fake.TextTurnAsync(turn, "done");
        };

        await fixture.RunAsync();

        Assert.AreEqual(1, executions);
        Assert.IsFalse(replies[0].GetProperty("result").GetProperty("success").GetBoolean());
        Assert.IsFalse(replies[1].GetProperty("result").GetProperty("success").GetBoolean());
        StringAssert.Contains(Output(replies[0]), "handler failed");
    }

    [TestMethod]
    public async Task BridgeImages_ConvertInlineAndFileResultsToNativeImageItems()
    {
        JsonElement reply = default;
        await using var fixture = new BridgeFixture([]);
        Directory.CreateDirectory(fixture.Path);
        var imagePath = Path.Combine(fixture.Path, "result.png");
        using var bitmap = new SKBitmap(1, 1);
        bitmap.Erase(SKColors.Red);
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        var bytes = encoded.ToArray();
        await File.WriteAllBytesAsync(imagePath, bytes);
        fixture.Tools = [Tool("images", (_, _) => Task.FromResult(new AgentToolResult(true,
            [new AgentToolResultItem.Image(Convert.ToBase64String(bytes), "image/png"), new AgentToolResultItem.LocalImage(imagePath, "image/png")])) )];
        fixture.Factory.Configure = server => server.OnTurn = async (fake, _, turn) =>
        {
            reply = await fake.ToolAsync("images", "images", turn, "call_tool", Call("images"));
            await fake.TextTurnAsync(turn, "done");
        };

        await fixture.RunAsync();

        var images = reply.GetProperty("result").GetProperty("contentItems").EnumerateArray().Where(item => item.GetProperty("type").GetString() == "inputImage").ToArray();
        Assert.AreEqual(2, images.Length);
        foreach (var result in images)
        {
            var url = result.GetProperty("imageUrl").GetString()!;
            StringAssert.StartsWith(url, "data:image/png;base64,");
            using var decoded = SKBitmap.Decode(Convert.FromBase64String(url["data:image/png;base64,".Length..]));
            Assert.AreEqual(1, decoded.Width);
            Assert.AreEqual(1, decoded.Height);
        }
    }

    [TestMethod]
    [DataRow("foreign-thread", "turn-1", "codealta")]
    [DataRow("thread-1", "foreign-turn", "codealta")]
    [DataRow("thread-1", "turn-1", "foreign-namespace")]
    public async Task UnownedDynamicRequests_AreRejectedWithoutExecutingTools(string thread, string turn, string toolNamespace)
    {
        var executions = 0;
        JsonElement reply = default;
        await using var fixture = new BridgeFixture([Tool("owned", (_, _) => { Interlocked.Increment(ref executions); return Task.FromResult(Result("should not run")); })]);
        fixture.Factory.Configure = server => server.OnTurn = async (fake, _, nativeTurn) =>
        {
            reply = await fake.ToolAsync("unowned", "unowned", turn, "call_tool", Call("owned"), thread, toolNamespace);
            await fake.TextTurnAsync(nativeTurn, "done");
        };

        await fixture.RunAsync();

        Assert.AreEqual(0, executions);
        Assert.IsTrue(reply.TryGetProperty("error", out _) || !reply.GetProperty("result").GetProperty("success").GetBoolean());
    }

    internal static AgentToolDefinition Tool(string name, AgentToolHandler handler) => new(new(name, "Scripted " + name, JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone()), handler);
    internal static AgentToolResult Result(string text) => new(true, [new AgentToolResultItem.Text(text)]);
    internal static JsonObject Call(string name) => new() { ["name"] = name, ["arguments"] = new JsonObject() };
    internal static string Output(JsonElement reply) => string.Join("\n", reply.GetProperty("result").GetProperty("contentItems").EnumerateArray().Where(item => item.GetProperty("type").GetString() == "inputText").Select(item => item.GetProperty("text").GetString()));
}

internal sealed class BridgeFixture(IReadOnlyList<AgentToolDefinition> tools) : IAsyncDisposable
{
    internal string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "codealta-codex-bridge-" + Guid.NewGuid().ToString("N"));
    internal ScriptedCodexFactory Factory { get; } = new();
    internal IReadOnlyList<AgentToolDefinition> Tools { get; set; } = tools;
    internal AgentPermissionRequestHandler Permission { get; set; } = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce));
    internal AgentUserInputRequestHandler? Input { get; set; }
    internal FileSystemAgentSessionStore Store => new(new(Path));
    internal IAgentSession? Session { get; private set; }
    private CodexModelProviderRuntime? _provider;
    private AgentRuntime? _runtime;

    internal async Task RunAsync(CancellationToken token = default)
    {
        Directory.CreateDirectory(Path);
        _provider = new(Factory.CreateOptions());
        _runtime = new(new("codex-server"), "Codex App Server", new()
        {
            StateRootPath = Path,
            Providers = [new() { Provider = _provider.RuntimeDescriptor, TurnExecutor = _provider.CreateTurnExecutor() }],
        });
        Session = await _runtime.CreateSessionAsync(new()
        {
            ProviderKey = "codex-server", Model = "test-model", WorkingDirectory = Path, Tools = Tools,
            OnPermissionRequest = Permission, OnUserInputRequest = Input,
        });
        await Session.SendAsync(new() { Input = AgentInput.Text("bridge test"), EnableUserInputTool = Input is not null }, token).WaitAsync(TimeSpan.FromSeconds(10));
    }

    public async ValueTask DisposeAsync()
    {
        if (Session is not null) await Session.DisposeAsync();
        if (_runtime is not null) await _runtime.DisposeAsync();
        if (_provider is not null) await _provider.DisposeAsync();
        await Factory.DisposeAsync();
        if (Directory.Exists(Path)) Directory.Delete(Path, true);
    }
}
