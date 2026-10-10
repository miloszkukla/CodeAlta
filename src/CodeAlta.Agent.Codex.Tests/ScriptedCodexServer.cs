using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using CodeAlta.Codex;

namespace CodeAlta.Agent.Codex.Tests;

internal sealed class ScriptedCodexFactory : IAsyncDisposable
{
    internal List<ScriptedCodexServer> Connections { get; } = [];
    internal List<CodexProcessOptions> ProcessOptions { get; } = [];
    internal Action<ScriptedCodexServer>? Configure { get; set; }

    internal CodexModelProviderRuntimeOptions CreateOptions(bool enabled = true, string? include = null, string? single = null, string? codexHome = null, TimeSpan? controlTimeout = null, string? hostPermissionMode = null) => new()
    {
        ProviderKey = "codex-server",
        Command = Environment.ProcessPath!,
        DefaultModelId = "test-model",
        IsEnabled = enabled,
        ModelsIncludeRegex = include,
        SingleModelId = single,
        CodexHome = codexHome,
        HostPermissionMode = hostPermissionMode,
        ControlTimeout = controlTimeout ?? TimeSpan.FromSeconds(2),
        Connect = ConnectAsync,
    };

    private Task<CodexClient> ConnectAsync(CodexProcessOptions options, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var server = new ScriptedCodexServer($"thread-{Connections.Count + 1}");
        Configure?.Invoke(server);
        Connections.Add(server);
        ProcessOptions.Add(options);
        return Task.FromResult(server.Client);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var connection in Connections) await connection.DisposeAsync();
    }
}

internal sealed class ScriptedCodexServer : IAsyncDisposable
{
    private readonly FrameStream _serverOutput = new();
    private readonly FrameStream _serverInput = new();
    private readonly StreamReader _requests;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Task _reader;
    private readonly ConcurrentBag<Task> _turns = [];
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _responses = new(StringComparer.Ordinal);
    private int _turn;
    internal ConcurrentQueue<JsonElement> Frames { get; } = new();
    internal CodexClient Client { get; }
    internal string ThreadId { get; set; }
    internal bool CanAcceptDirectInput { get; set; } = true;
    internal bool RequiresOpenaiAuth { get; set; }
    internal bool HasAccount { get; set; }
    internal Func<ScriptedCodexServer, JsonElement, string, Task>? OnTurn { get; set; }
    internal Func<ScriptedCodexServer, JsonElement, Task<bool>>? OnRequest { get; set; }
    internal List<JsonObject> NativeTurns { get; } = [];
    internal List<JsonObject> NativeItems { get; } = [];
    internal List<JsonObject> BackgroundTerminals { get; } = [];
    internal ConcurrentDictionary<string, JsonObject> NativeThreads { get; } = new(StringComparer.Ordinal);
    internal ConcurrentDictionary<string, List<JsonObject>> ThreadTurns { get; } = new(StringComparer.Ordinal);
    internal ConcurrentDictionary<string, List<JsonObject>> ThreadItems { get; } = new(StringComparer.Ordinal);
    internal int PageSize { get; set; } = 50;
    internal Func<ScriptedCodexServer, JsonElement, Task>? OnCompact { get; set; }
    internal TaskCompletionSource TurnStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Interrupted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal bool FailResponseWrites { get => _serverInput.FailResponseWrites; set => _serverInput.FailResponseWrites = value; }
    internal TaskCompletionSource FailHostReplyFor(string rpcId)
    {
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _serverInput.ResponseWriteFailure = (rpcId, failed);
        return failed;
    }
    internal ScriptedWriteBlock BlockNextClientWrite(string method, bool ignoreCancellation = false)
    {
        var block = new ScriptedWriteBlock(method, ignoreCancellation);
        _serverInput.WriteBlock = block;
        return block;
    }

    internal ScriptedCodexServer(string threadId)
    {
        ThreadId = threadId;
        Client = new(_serverOutput, _serverInput, new() { LeaveOpen = true, RequestTimeout = TimeSpan.FromSeconds(2) });
        _requests = new(_serverInput, Encoding.UTF8, leaveOpen: true);
        _reader = ReadAsync();
    }

    internal JsonElement[] Requests(string method) => Frames.Where(frame => frame.TryGetProperty("method", out var value) && value.GetString() == method).ToArray();

    private async Task ReadAsync()
    {
        try
        {
            while (await _requests.ReadLineAsync(_lifetime.Token) is { } line)
            {
                using var document = JsonDocument.Parse(line);
                var frame = document.RootElement.Clone();
                Frames.Enqueue(frame);
                if (!frame.TryGetProperty("method", out var methodValue))
                {
                    if (frame.TryGetProperty("id", out var responseId) && _responses.TryRemove(responseId.GetRawText(), out var response)) response.TrySetResult(frame);
                    continue;
                }
                if (OnRequest is { } handler && await handler(this, frame)) continue;
                switch (methodValue.GetString())
                {
                    case "thread/start":
                    case "thread/resume":
                        var resumed = methodValue.GetString() == "thread/resume" ? frame.GetProperty("params").GetProperty("threadId").GetString() : null;
                        if (resumed is not null && !NativeThreads.ContainsKey(resumed)) ThreadId = resumed;
                        await ReplyAsync(frame, ThreadResponse(resumed));
                        break;
                    case "turn/start":
                        var turnId = $"turn-{++_turn}";
                        await ReplyAsync(frame, new JsonObject { ["turn"] = new JsonObject { ["id"] = turnId, ["status"] = "inProgress", ["items"] = new JsonArray() } });
                        TurnStarted.TrySetResult();
                        _turns.Add(OnTurn is { } turn ? turn(this, frame, turnId) : TextTurnAsync(turnId, "answer"));
                        break;
                    case "turn/interrupt":
                        await ReplyAsync(frame, new JsonObject());
                        Interrupted.TrySetResult();
                        break;
                    case "turn/steer":
                        await ReplyAsync(frame, new JsonObject { ["turnId"] = frame.GetProperty("params").GetProperty("expectedTurnId").GetString() });
                        break;
                    case "thread/read":
                        var readId = frame.GetProperty("params").GetProperty("threadId").GetString()!;
                        var readThread = ThreadResponse(readId)["thread"]!.DeepClone();
                        if (frame.GetProperty("params").TryGetProperty("includeTurns", out var includeTurns) && includeTurns.GetBoolean())
                            readThread["turns"] = new JsonArray((ThreadTurns.TryGetValue(readId, out var readTurns) ? readTurns : readId == ThreadId ? NativeTurns : []).Select(static turn => (JsonNode)turn.DeepClone()).ToArray());
                        await ReplyAsync(frame, new JsonObject { ["thread"] = readThread });
                        break;
                    case "thread/list":
                        var ancestor = frame.GetProperty("params").TryGetProperty("ancestorThreadId", out var ancestorId) ? ancestorId.GetString() : null;
                        await ReplyAsync(frame, Page(frame, NativeThreads.Values.Where(thread => ancestor is null || DescendsFrom(thread, ancestor)).OrderBy(thread => thread["id"]!.GetValue<string>(), StringComparer.Ordinal).ToArray()));
                        break;
                    case "thread/turns/list":
                        var historyThread = frame.GetProperty("params").GetProperty("threadId").GetString()!;
                        await ReplyAsync(frame, Page(frame, ThreadTurns.TryGetValue(historyThread, out var turns) ? turns : historyThread == ThreadId ? NativeTurns : []));
                        break;
                    case "thread/items/list":
                        var turnFilter = frame.GetProperty("params").TryGetProperty("turnId", out var requestedTurn) ? requestedTurn.GetString() : null;
                        var itemThread = frame.GetProperty("params").GetProperty("threadId").GetString()!;
                        var historyItems = ThreadItems.TryGetValue(itemThread, out var items) ? items : itemThread == ThreadId ? NativeItems : [];
                        await ReplyAsync(frame, Page(frame, historyItems.Where(item => turnFilter is null || item["turnId"]!.GetValue<string>() == turnFilter).ToArray()));
                        break;
                    case "thread/inject_items":
                        await ReplyAsync(frame, new JsonObject());
                        break;
                    case "thread/compact/start":
                        await ReplyAsync(frame, new JsonObject());
                        _turns.Add(OnCompact is { } compact ? compact(this, frame) : CompactTurnAsync("compact-" + ++_turn));
                        break;
                    case "thread/backgroundTerminals/list":
                        await ReplyAsync(frame, Page(frame, BackgroundTerminals));
                        break;
                    case "thread/backgroundTerminals/terminate":
                        var processId = frame.GetProperty("params").GetProperty("processId").GetString();
                        await ReplyAsync(frame, new JsonObject { ["terminated"] = BackgroundTerminals.RemoveAll(item => item["processId"]!.GetValue<string>() == processId) != 0 });
                        break;
                    case "account/read":
                        await ReplyAsync(frame, new JsonObject
                        {
                            ["requiresOpenaiAuth"] = RequiresOpenaiAuth,
                            ["account"] = HasAccount ? new JsonObject { ["type"] = "apiKey" } : null,
                        });
                        break;
                    case "model/list":
                        await ReplyAsync(frame, new JsonObject { ["data"] = new JsonArray(Model("test-model")), ["nextCursor"] = null });
                        break;
                    default:
                        await ErrorAsync(frame, -32601, "Unscripted method");
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (_lifetime.IsCancellationRequested) { }
        catch (ChannelClosedException) when (_lifetime.IsCancellationRequested) { }
    }

    private JsonObject Page(JsonElement request, IReadOnlyList<JsonObject> items)
    {
        var parameters = request.GetProperty("params");
        var cursor = parameters.TryGetProperty("cursor", out var value) && value.ValueKind == JsonValueKind.String ? int.Parse(value.GetString()!, System.Globalization.CultureInfo.InvariantCulture) : 0;
        var data = items.Skip(cursor).Take(PageSize).Select(static item => (JsonNode)item.DeepClone()).ToArray();
        return new() { ["data"] = new JsonArray(data), ["nextCursor"] = cursor + data.Length < items.Count ? (cursor + data.Length).ToString(System.Globalization.CultureInfo.InvariantCulture) : null };
    }

    private bool DescendsFrom(JsonObject thread, string ancestor)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var current = thread;
        while (current["parentThreadId"]?.GetValue<string>() is { } parent && seen.Add(parent))
        {
            if (parent == ancestor) return true;
            if (!NativeThreads.TryGetValue(parent, out current)) return false;
        }
        return false;
    }

    private JsonObject ThreadResponse(string? threadId = null)
    {
        var response = JsonNode.Parse("""
            {"model":"test-model","modelProvider":"openai","cwd":"/workspace","approvalPolicy":"never","approvalsReviewer":"user","sandbox":{"type":"readOnly"},"thread":{"id":"thread","sessionId":"session","cliVersion":"0.162.1","modelProvider":"openai","cwd":"/workspace","createdAt":100,"updatedAt":101,"ephemeral":false,"preview":"","projectId":null,"source":"appServer","status":{"type":"idle"},"turns":[]}}
            """)!.AsObject();
        if (threadId is not null && NativeThreads.TryGetValue(threadId, out var thread)) response["thread"] = thread.DeepClone();
        else response["thread"]!["id"] = threadId ?? ThreadId;
        response["thread"]!["canAcceptDirectInput"] = CanAcceptDirectInput;
        if (threadId is not null && NativeThreads.TryGetValue(threadId, out var described) && described["canAcceptDirectInput"] is { } accepts)
            response["thread"]!["canAcceptDirectInput"] = accepts.DeepClone();
        return response;
    }

    internal JsonObject DescribeChild(string threadId, string parentThreadId, string workingDirectory, string nativeSessionId = "session")
    {
        var thread = ThreadResponse()["thread"]!.DeepClone().AsObject();
        thread["id"] = threadId;
        thread["parentThreadId"] = parentThreadId;
        thread["sessionId"] = nativeSessionId;
        thread["cwd"] = workingDirectory;
        thread["canAcceptDirectInput"] = false;
        NativeThreads[threadId] = thread;
        return thread;
    }

    internal Task StartChildThreadAsync(string threadId) => NotifyAsync("thread/started", new JsonObject { ["thread"] = NativeThreads[threadId].DeepClone() });
    internal Task ProveChildAsync(string parentThreadId, string parentTurnId, string childThreadId) => ItemAsync("item/completed", parentTurnId, new JsonObject
    {
        ["type"] = "subAgentActivity", ["id"] = "spawn-" + childThreadId, ["agentThreadId"] = childThreadId, ["agentPath"] = "root/" + childThreadId, ["kind"] = "started",
    }, parentThreadId);

    internal static JsonObject Model(string id, bool hidden = false) => new()
    {
        ["id"] = id,
        ["model"] = id,
        ["displayName"] = "Display " + id,
        ["description"] = "Scripted model",
        ["defaultReasoningEffort"] = "high",
        ["hidden"] = hidden,
        ["isDefault"] = false,
        ["supportedReasoningEfforts"] = new JsonArray(new JsonObject { ["reasoningEffort"] = "high", ["description"] = "More reasoning" }),
    };

    internal Task ReplyAsync(JsonElement request, JsonNode result) => SendAsync(new JsonObject { ["id"] = JsonNode.Parse(request.GetProperty("id").GetRawText()), ["result"] = result });
    internal Task ErrorAsync(JsonElement request, long code, string message) => SendAsync(new JsonObject
    {
        ["id"] = JsonNode.Parse(request.GetProperty("id").GetRawText()),
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
    });
    internal Task NotifyAsync(string method, JsonObject parameters) => SendAsync(new JsonObject { ["method"] = method, ["params"] = parameters });
    internal Task SendAsync(JsonObject frame) => _serverOutput.WriteAsync(Encoding.UTF8.GetBytes(frame.ToJsonString() + "\n")).AsTask();
    internal async Task<JsonElement> RequestHostAsync(string id, string method, JsonObject parameters)
    {
        var response = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_responses.TryAdd(JsonSerializer.Serialize(id), response)) throw new InvalidOperationException("Duplicate scripted RPC request identity.");
        await SendAsync(new JsonObject { ["id"] = id, ["method"] = method, ["params"] = parameters });
        return await response.Task.WaitAsync(TimeSpan.FromSeconds(5), _lifetime.Token);
    }
    internal Task<JsonElement> ToolAsync(string rpcId, string callId, string turnId, string tool, JsonObject arguments, string? threadId = null, string? toolNamespace = "codealta")
        => RequestHostAsync(rpcId, "item/tool/call", new JsonObject
        {
            ["threadId"] = threadId ?? ThreadId, ["turnId"] = turnId, ["callId"] = callId,
            ["namespace"] = toolNamespace, ["tool"] = tool, ["arguments"] = arguments,
        });

    internal async Task TextTurnAsync(string turnId, string text, string? threadId = null)
    {
        await ItemAsync("item/completed", turnId, new JsonObject { ["type"] = "agentMessage", ["id"] = "answer-" + turnId, ["text"] = text, ["phase"] = "final_answer" }, threadId);
        await CompleteAsync(turnId, threadId: threadId);
    }

    internal Task StartNativeTurnAsync(string turnId, string? threadId = null) => NotifyAsync("turn/started", new JsonObject
    {
        ["threadId"] = threadId ?? ThreadId, ["turn"] = Turn(turnId, "inProgress"),
    });
    internal async Task CompactTurnAsync(string turnId)
    {
        await StartNativeTurnAsync(turnId);
        await ItemAsync("item/completed", turnId, new JsonObject { ["type"] = "contextCompaction", ["id"] = "compaction-" + turnId });
        await CompleteAsync(turnId);
    }
    internal static JsonObject Turn(string id, string status, params JsonObject[] items) => new()
    {
        ["id"] = id, ["status"] = status, ["items"] = new JsonArray(items.Select(static item => (JsonNode)item.DeepClone()).ToArray()),
    };
    internal static JsonObject UserMessage(string id, string clientId, string text) => new()
    {
        ["type"] = "userMessage", ["id"] = id, ["clientId"] = clientId, ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
    };
    internal static JsonObject ItemEntry(string turn, JsonObject item) => new() { ["turnId"] = turn, ["item"] = item.DeepClone(), ["startedAtMs"] = 100L, ["completedAtMs"] = 101L };
    internal static JsonObject Background(string process, string item = "background") => new()
    {
        ["processId"] = process, ["itemId"] = item, ["command"] = "synthetic background " + process, ["cwd"] = "/workspace", ["osPid"] = 123U,
    };

    internal Task ItemAsync(string method, string turnId, JsonObject item, string? threadId = null) => NotifyAsync(method, new JsonObject
    {
        ["threadId"] = threadId ?? ThreadId, ["turnId"] = turnId, ["item"] = item,
        [method == "item/started" ? "startedAtMs" : "completedAtMs"] = 100L,
    });
    internal static JsonObject Command(string id, string status, string output = "") => new()
    {
        ["type"] = "commandExecution", ["id"] = id, ["command"] = "synthetic-command " + id,
        ["cwd"] = "/workspace", ["commandActions"] = new JsonArray(), ["status"] = status, ["aggregatedOutput"] = output,
    };
    internal Task CompleteAsync(string turnId, string status = "completed", string? error = null, string? threadId = null) => NotifyAsync("turn/completed", new JsonObject
    {
        ["threadId"] = threadId ?? ThreadId,
        ["turn"] = new JsonObject { ["id"] = turnId, ["status"] = status, ["items"] = new JsonArray(),
            ["error"] = error is null ? null : new JsonObject { ["message"] = error, ["codexErrorInfo"] = null, ["additionalDetails"] = null } },
    });
    internal void Disconnect() => _serverOutput.Complete();
    public async ValueTask DisposeAsync()
    {
        await Client.DisposeAsync();
        await _lifetime.CancelAsync();
        _serverOutput.Complete();
        _serverInput.Complete();
        await _reader;
        try { await Task.WhenAll(_turns); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        _requests.Dispose();
        _lifetime.Dispose();
    }

    private sealed class FrameStream : Stream
    {
        private readonly Channel<byte[]> _buffers = Channel.CreateUnbounded<byte[]>();
        private byte[]? _current;
        private int _offset;
        internal bool FailResponseWrites { get; set; }
        internal (string Id, TaskCompletionSource Failed)? ResponseWriteFailure { get; set; }
        internal ScriptedWriteBlock? WriteBlock { get; set; }
        internal void Complete() => _buffers.Writer.TryComplete();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length == 0) return 0;
            while (_current is null || _offset == _current.Length)
            {
                if (!await _buffers.Reader.WaitToReadAsync(cancellationToken)) return 0;
                if (!_buffers.Reader.TryRead(out _current)) continue;
                _offset = 0;
            }
            var count = Math.Min(buffer.Length, _current.Length - _offset);
            _current.AsMemory(_offset, count).CopyTo(buffer);
            _offset += count;
            return count;
        }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (ResponseWriteFailure is { } failure)
            {
                using var document = JsonDocument.Parse(buffer);
                if (!document.RootElement.TryGetProperty("method", out _) && document.RootElement.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() == failure.Id)
                {
                    ResponseWriteFailure = null;
                    failure.Failed.TrySetResult();
                    throw new IOException("Scripted owned child reply write failed.");
                }
            }
            if (WriteBlock is { } block)
            {
                using var document = JsonDocument.Parse(buffer);
                if (document.RootElement.TryGetProperty("method", out var method) && method.GetString() == block.Method)
                {
                    WriteBlock = null;
                    block.Entered.TrySetResult();
                    if (block.IgnoreCancellation) await block.Release.Task;
                    else await block.Release.Task.WaitAsync(cancellationToken);
                }
            }
            if (FailResponseWrites)
            {
                using var document = JsonDocument.Parse(buffer);
                if (!document.RootElement.TryGetProperty("method", out _)) throw new IOException("Scripted reply write failed.");
            }
            await _buffers.Writer.WriteAsync(buffer.ToArray(), cancellationToken);
        }
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}

internal sealed class ScriptedWriteBlock(string method, bool ignoreCancellation = false)
{
    internal string Method { get; } = method;
    internal bool IgnoreCancellation { get; } = ignoreCancellation;
    internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}
