using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using CodeAlta.Codex;

namespace CodeAlta.Codex.Tests;

[TestClass]
public sealed class CodexClientTests
{
    [TestMethod]
    public async Task Requests_CorrelateOutOfOrderWhileNotificationsAreQueued()
    {
        await using var fixture = new ConnectionFixture();
        var first = fixture.Client.AccountReadAsync(new());
        var second = fixture.Client.AccountReadAsync(new());
        using var firstFrame = await fixture.ReadAsync();
        using var secondFrame = await fixture.ReadAsync();
        Assert.AreEqual("account/read", firstFrame.RootElement.GetProperty("method").GetString());
        Assert.IsFalse(firstFrame.RootElement.TryGetProperty("jsonrpc", out _));
        await fixture.SendAsync("""{"method":"item/agentMessage/delta","params":{"threadId":"thread","turnId":"turn","itemId":"item","delta":"hello"}}""");
        await fixture.SendAsync($"{{\"id\":{secondFrame.RootElement.GetProperty("id")},\"result\":{{\"requiresOpenaiAuth\":false}}}}");
        Assert.IsFalse((await second.WithinAsync(TestTime.Seconds(5))).RequiresOpenaiAuth);
        Assert.IsFalse(first.IsCompleted);
        var message = await fixture.Client.Messages.ReadAsync().AsTask().WithinAsync(TestTime.Seconds(5));
        Assert.IsInstanceOfType<CodexNotification<AgentMessageDeltaNotification>>(message);
        Assert.AreEqual("hello", ((CodexNotification<AgentMessageDeltaNotification>)message).Parameters.Delta);
        await fixture.SendAsync($"{{\"id\":{firstFrame.RootElement.GetProperty("id")},\"result\":{{\"requiresOpenaiAuth\":true}}}}");
        Assert.IsTrue((await first.WithinAsync(TestTime.Seconds(5))).RequiresOpenaiAuth);
        Assert.AreEqual(0, fixture.Client.PendingCount);
    }

    [TestMethod]
    [DataRow("1")]
    [DataRow("\"1\"")]
    public async Task ServerToolRequest_RepliesWithOriginalIdWhileClientCallIsPending(string wireId)
    {
        await using var fixture = new ConnectionFixture();
        var pending = fixture.Client.AccountReadAsync(new());
        using var outbound = await fixture.ReadAsync();
        await fixture.SendAsync($"{{\"id\":{wireId},\"method\":\"item/tool/call\",\"params\":{{\"threadId\":\"thread\",\"turnId\":\"turn\",\"callId\":\"call\",\"tool\":\"read\",\"arguments\":{{\"path\":\"a.txt\"}}}}}}");
        var message = await fixture.Client.Messages.ReadAsync().AsTask().WithinAsync(TestTime.Seconds(5));
        Assert.IsInstanceOfType<CodexServerRequest<DynamicToolCallParams, DynamicToolCallContentItems>>(message);
        var request = (CodexServerRequest<DynamicToolCallParams, DynamicToolCallContentItems>)message;
        Assert.AreEqual("a.txt", request.Parameters.Arguments.GetProperty("path").GetString());
        await request.ReplyAsync(new() { Success = true, ContentItems = [new DynamicToolCallOutputContentItem.InputTextDynamicToolCallOutputContentItem { Text = "contents" }] });
        using var response = await fixture.ReadAsync();
        Assert.AreEqual(wireId, response.RootElement.GetProperty("id").GetRawText());
        Assert.IsTrue(response.RootElement.GetProperty("result").GetProperty("success").GetBoolean());
        Assert.AreEqual("contents", response.RootElement.GetProperty("result").GetProperty("contentItems")[0].GetProperty("text").GetString());
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => request.ReplyAsync(new() { Success = false, ContentItems = [] }));
        Assert.IsFalse(pending.IsCompleted);
        await fixture.SendAsync("""{"id":1,"result":{"requiresOpenaiAuth":false}}""");
        await pending.WithinAsync(TestTime.Seconds(5));
    }

    [TestMethod]
    public async Task UnknownRequests_AreRejected_AndUnknownNotificationsAreRetained()
    {
        await using var fixture = new ConnectionFixture();
        await fixture.SendAsync("""{"id":"new-method","method":"future/request","params":{}}""");
        using var error = await fixture.ReadAsync();
        Assert.AreEqual("new-method", error.RootElement.GetProperty("id").GetString());
        Assert.AreEqual(-32601L, error.RootElement.GetProperty("error").GetProperty("code").GetInt64());
        await fixture.SendAsync("""{"method":"future/event","params":{"value":42}}""");
        var message = (CodexUnknownNotification)await fixture.Client.Messages.ReadAsync().AsTask().WithinAsync(TestTime.Seconds(5));
        Assert.AreEqual("future/event", message.Method);
        Assert.AreEqual(42, message.Parameters.GetProperty("value").GetInt32());
    }

    [TestMethod]
    [DataRow("item/started", "{\"threadId\":\"thread\",\"turnId\":\"turn\",\"item\":{\"type\":\"futureItem\",\"id\":\"item\"}}")]
    [DataRow("turn/completed", "{\"threadId\":\"thread\",\"turn\":{\"id\":\"turn\",\"items\":[],\"status\":\"futureStatus\"}}")]
    public async Task NewNotificationVariants_AreRetainedWithoutFailingPendingCalls(string method, string parameters)
    {
        await using var fixture = new ConnectionFixture();
        var pending = fixture.Client.AccountReadAsync(new());
        using var outbound = await fixture.ReadAsync();
        await fixture.SendAsync($"{{\"method\":\"{method}\",\"params\":{parameters}}}");
        var message = (CodexUnknownNotification)await fixture.Client.Messages.ReadAsync().AsTask().WithinAsync(TestTime.Seconds(5));
        Assert.AreEqual(method, message.Method);
        Assert.AreEqual(parameters, message.Parameters.GetRawText());
        await fixture.SendAsync("""{"id":1,"result":{"requiresOpenaiAuth":false}}""");
        Assert.IsFalse((await pending.WithinAsync(TestTime.Seconds(5))).RequiresOpenaiAuth);
    }

    [TestMethod]
    public async Task UndecodableServerRequest_IsRejectedWithoutFailingPendingCalls()
    {
        await using var fixture = new ConnectionFixture();
        var pending = fixture.Client.AccountReadAsync(new());
        using var outbound = await fixture.ReadAsync();
        await fixture.SendAsync("""{"id":"invalid","method":"item/tool/call","params":{"threadId":"thread","arguments":{}}}""");
        using var rejection = await fixture.ReadAsync();
        Assert.AreEqual("invalid", rejection.RootElement.GetProperty("id").GetString());
        Assert.AreEqual(-32602L, rejection.RootElement.GetProperty("error").GetProperty("code").GetInt64());
        await fixture.SendAsync("""{"id":1,"result":{"requiresOpenaiAuth":false}}""");
        Assert.IsFalse((await pending.WithinAsync(TestTime.Seconds(5))).RequiresOpenaiAuth);
    }

    [TestMethod]
    public async Task ThreadAndTurnContracts_AreDeserializedThroughConnection()
    {
        await using var fixture = new ConnectionFixture();
        var threadCall = fixture.Client.ThreadStartAsync(new() { Model = "test-model", Cwd = "/workspace", ApprovalPolicy = new AskForApproval.Never(), Sandbox = SandboxMode.WorkspaceWrite });
        using var threadRequest = await fixture.ReadAsync();
        Assert.AreEqual("thread/start", threadRequest.RootElement.GetProperty("method").GetString());
        Assert.AreEqual("never", threadRequest.RootElement.GetProperty("params").GetProperty("approvalPolicy").GetString());
        await fixture.SendAsync("""
            {"id":1,"result":{"model":"test-model","modelProvider":"openai","cwd":"/workspace","approvalPolicy":"never","approvalsReviewer":"user","sandbox":{"type":"workspaceWrite","writableRoots":["/workspace"],"networkAccess":false},"thread":{"id":"thread","sessionId":"session","cliVersion":"0.180.0","modelProvider":"openai","cwd":"/workspace","createdAt":100,"updatedAt":101,"ephemeral":true,"preview":"","projectId":null,"source":"appServer","status":{"type":"idle"},"turns":[]}}}
            """);
        var thread = await threadCall.WithinAsync(TestTime.Seconds(5));
        Assert.AreEqual("thread", thread.Thread.Id);
        Assert.AreEqual("session", thread.Thread.SessionId);
        Assert.AreEqual("test-model", thread.Model);
        Assert.IsInstanceOfType<SessionSource.AppServer>(thread.Thread.Source);
        Assert.IsInstanceOfType<ThreadStatus.IdleThreadStatus>(thread.Thread.Status);
        Assert.IsInstanceOfType<AskForApproval.Never>(thread.ApprovalPolicy);
        Assert.AreEqual(ApprovalsReviewer.User, thread.ApprovalsReviewer);
        var sandbox = (SandboxPolicy.WorkspaceWriteSandboxPolicy)thread.Sandbox;
        CollectionAssert.AreEqual(new[] { "/workspace" }, sandbox.WritableRoots!.Select(path => path.ToString()).ToArray());
        Assert.AreEqual(false, sandbox.NetworkAccess);
        Assert.IsNull(thread.Thread.ProjectId);

        var turnCall = fixture.Client.TurnStartAsync(new() { ThreadId = thread.Thread.Id, Input = [new UserInput.TextUserInput { Text = "inspect" }] });
        using var turnRequest = await fixture.ReadAsync();
        Assert.AreEqual("turn/start", turnRequest.RootElement.GetProperty("method").GetString());
        var input = turnRequest.RootElement.GetProperty("params").GetProperty("input")[0];
        Assert.AreEqual("text", input.GetProperty("type").GetString());
        Assert.AreEqual("inspect", input.GetProperty("text").GetString());
        await fixture.SendAsync("""{"id":2,"result":{"turn":{"id":"turn","status":"inProgress","items":[{"type":"userMessage","id":"input","content":[{"type":"text","text":"inspect","text_elements":[]}]}]}}}""");
        var started = await turnCall.WithinAsync(TestTime.Seconds(5));
        Assert.AreEqual(TurnStatus.InProgress, started.Turn.Status);
        var userMessage = (ThreadItem.UserMessageThreadItem)started.Turn.Items.Single();
        Assert.AreEqual("inspect", ((UserInput.TextUserInput)userMessage.Content.Single()).Text);
        await fixture.SendAsync("""{"method":"turn/completed","params":{"threadId":"thread","turn":{"id":"turn","status":"completed","items":[{"type":"agentMessage","id":"answer","text":"done","phase":"final_answer"}],"completedAt":102,"durationMs":500}}}""");
        var message = (CodexNotification<TurnCompletedNotification>)await fixture.Client.Messages.ReadAsync().AsTask().WithinAsync(TestTime.Seconds(5));
        Assert.AreEqual(thread.Thread.Id, message.Parameters.ThreadId);
        Assert.AreEqual(started.Turn.Id, message.Parameters.Turn.Id);
        Assert.AreEqual(TurnStatus.Completed, message.Parameters.Turn.Status);
        Assert.AreEqual(500L, message.Parameters.Turn.DurationMs);
        var answer = (ThreadItem.AgentMessageThreadItem)message.Parameters.Turn.Items.Single();
        Assert.AreEqual("answer", answer.Id);
        Assert.AreEqual("done", answer.Text);
        Assert.AreEqual(MessagePhase.FinalAnswer, answer.Phase);
    }

    [TestMethod]
    public void RequestIds_PreserveWireTypeAndRejectInvalidTokens()
    {
        var numeric = CodexRequestId.Read(JsonElement.Parse("9"));
        var text = CodexRequestId.Read(JsonElement.Parse("\"9\""));
        Assert.AreNotEqual(numeric, text);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartArray();
            numeric.Write(writer);
            text.Write(writer);
            writer.WriteEndArray();
        }
        Assert.AreEqual("[9,\"9\"]", Encoding.UTF8.GetString(stream.ToArray()));
        foreach (var invalid in new[] { "null", "1.5", "9223372036854775808" })
            Assert.ThrowsExactly<JsonException>(() => CodexRequestId.Read(JsonElement.Parse(invalid)));
    }

    [TestMethod]
    public async Task TurnStart_ExplicitNullServiceTier_IsSentInFrame()
    {
        await using var fixture = new ConnectionFixture();
        var pending = fixture.Client.TurnStartAsync(new() { ThreadId = "thread", Input = [], ServiceTier = new(null) });
        using var frame = await fixture.ReadAsync();
        var parameters = frame.RootElement.GetProperty("params");
        Assert.AreEqual(JsonValueKind.Null, parameters.GetProperty("serviceTier").ValueKind);
        Assert.IsFalse(parameters.TryGetProperty("serviceTierForTurn", out _));
        await fixture.SendAsync("""{"id":1,"result":{"turn":{"id":"turn","status":"inProgress","items":[]}}}""");
        Assert.AreEqual("turn", (await pending.WithinAsync(TestTime.Seconds(5))).Turn.Id);
    }

    [TestMethod]
    public async Task TurnStart_StandardSpeedAppliesOnlyToTheCurrentTurn()
    {
        await using var fixture = new ConnectionFixture();
        var pending = fixture.Client.TurnStartAsync(new() { ThreadId = "thread", Input = [], ServiceTierForTurn = "default" });
        using var frame = await fixture.ReadAsync();
        Assert.AreEqual("turn/start", frame.RootElement.GetProperty("method").GetString());
        var parameters = frame.RootElement.GetProperty("params");
        Assert.AreEqual("thread", parameters.GetProperty("threadId").GetString());
        Assert.IsFalse(parameters.TryGetProperty("serviceTier", out _));
        Assert.AreEqual("default", parameters.GetProperty("serviceTierForTurn").GetString());
        await fixture.SendAsync("""{"id":1,"result":{"turn":{"id":"turn","status":"inProgress","items":[]}}}""");
        Assert.AreEqual("turn", (await pending.WithinAsync(TestTime.Seconds(5))).Turn.Id);
    }

    [TestMethod]
    public async Task RpcErrors_PreserveCodeAndOwnedData_WithoutClosingConnection()
    {
        await using var fixture = new ConnectionFixture();
        var pending = fixture.Client.AccountReadAsync(new());
        using var outbound = await fixture.ReadAsync();
        await fixture.SendAsync("""{"id":1,"error":{"code":-32000,"message":"not ready","data":{"retry":false}}}""");
        var error = await Assert.ThrowsExactlyAsync<CodexRpcException>(() => pending);
        Assert.AreEqual(-32000L, error.Code);
        Assert.AreEqual("not ready", error.Message);
        Assert.IsFalse(error.Details!.Value.GetProperty("retry").GetBoolean());
        await fixture.Client.NotifyInitializedAsync();
        using var notification = await fixture.ReadAsync();
        Assert.AreEqual("initialized", notification.RootElement.GetProperty("method").GetString());
        Assert.IsFalse(notification.RootElement.TryGetProperty("id", out _));
    }

    [TestMethod]
    public async Task Cancellation_RemovesPendingCall_AndIgnoresItsLateResponse()
    {
        await using var fixture = new ConnectionFixture();
        using var cancellation = new CancellationTokenSource();
        var canceled = fixture.Client.AccountReadAsync(new(), cancellation.Token);
        using var first = await fixture.ReadAsync();
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => canceled);
        Assert.AreEqual(0, fixture.Client.PendingCount);
        var next = fixture.Client.AccountReadAsync(new());
        using var second = await fixture.ReadAsync();
        await fixture.SendAsync("""{"id":1,"result":{"requiresOpenaiAuth":true}}""");
        await fixture.SendAsync("""{"id":2,"result":{"requiresOpenaiAuth":false}}""");
        Assert.IsFalse((await next.WithinAsync(TestTime.Seconds(5))).RequiresOpenaiAuth);
    }

    [TestMethod]
    public async Task Deadline_RemovesPendingCall()
    {
        await using var fixture = new ConnectionFixture(new() { RequestTimeout = TestTime.Milliseconds(50), LeaveOpen = true });
        await Assert.ThrowsExactlyAsync<TimeoutException>(() => fixture.Client.AccountReadAsync(new()));
        Assert.AreEqual(0, fixture.Client.PendingCount);
    }

    [TestMethod]
    public async Task Eof_FailsAllPendingAndFutureCalls()
    {
        await using var fixture = new ConnectionFixture();
        var first = fixture.Client.AccountReadAsync(new());
        var second = fixture.Client.AccountReadAsync(new());
        fixture.ServerOutput.Complete();
        await Assert.ThrowsAsync<IOException>(() => first.WithinAsync(TestTime.Seconds(5)));
        await Assert.ThrowsAsync<IOException>(() => second.WithinAsync(TestTime.Seconds(5)));
        await Assert.ThrowsAsync<IOException>(() => fixture.Client.AccountReadAsync(new()));
        Assert.AreEqual(0, fixture.Client.PendingCount);
    }

    [TestMethod]
    [DataRow("[]")]
    [DataRow("{")]
    [DataRow("{\"id\":null,\"result\":{}}")]
    [DataRow("{\"id\":1,\"result\":{},\"error\":{}}")]
    [DataRow("{\"id\":1,\"error\":{\"accessToken\":\"synthetic-secret\"}}")]
    public async Task MalformedFrames_FailPendingWithoutLeakingPayload(string frame)
    {
        await using var fixture = new ConnectionFixture();
        var pending = fixture.Client.AccountReadAsync(new());
        await fixture.SendAsync(frame);
        var error = await Assert.ThrowsAsync<IOException>(() => pending.WithinAsync(TestTime.Seconds(5)));
        Assert.IsFalse(error.ToString().Contains("synthetic-secret", StringComparison.Ordinal));
        Assert.AreEqual(0, fixture.Client.PendingCount);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    public async Task IncomingFrameLimit_IsInclusive(int extraBytes)
    {
        const int limit = 96;
        await using var fixture = new ConnectionFixture(new() { MaximumFrameBytes = limit, LeaveOpen = true });
        var pending = fixture.Client.AccountReadAsync(new());
        const string response = """{"id":1,"result":{"requiresOpenaiAuth":false}}""";
        await fixture.SendAsync(response.PadRight(limit + extraBytes));
        if (extraBytes == 0) Assert.IsFalse((await pending.WithinAsync(TestTime.Seconds(5))).RequiresOpenaiAuth);
        else await Assert.ThrowsAsync<IOException>(() => pending.WithinAsync(TestTime.Seconds(5)));
    }

    [TestMethod]
    public async Task QueueOverflow_FailsCallInsteadOfBlockingResponseReader()
    {
        await using var fixture = new ConnectionFixture(new() { IncomingMessageCapacity = 1, LeaveOpen = true });
        var pending = fixture.Client.AccountReadAsync(new());
        await fixture.SendAsync("""{"method":"future/one","params":{}}""");
        Assert.IsTrue(await fixture.Client.Messages.WaitToReadAsync().AsTask().WithinAsync(TestTime.Seconds(5)));
        await fixture.SendAsync("""{"method":"future/two","params":{}}""");
        await fixture.SendAsync("""{"id":1,"result":{"requiresOpenaiAuth":false}}""");
        await fixture.SendAsync("""{"id":"approval","method":"item/tool/call","params":{"threadId":"t","turnId":"u","callId":"c","tool":"x","arguments":{}}}""");
        var error = await Assert.ThrowsAsync<IOException>(() => pending.WithinAsync(TestTime.Seconds(5)));
        StringAssert.Contains(error.Message, "queue is full");
    }

    [TestMethod]
    public async Task CancellationDuringWrite_CompletesFrameBeforeNextWrite()
    {
        using var cancellation = new CancellationTokenSource();
        var output = new InterceptedStream((_, token) => { cancellation.Cancel(); Assert.IsFalse(token.IsCancellationRequested); });
        await using var fixture = new ConnectionFixture(serverInput: output);
        await Assert.ThrowsAsync<OperationCanceledException>(() => fixture.Client.AccountReadAsync(new(), cancellation.Token));
        using var first = await fixture.ReadAsync();
        Assert.AreEqual(1L, first.RootElement.GetProperty("id").GetInt64());
        await fixture.Client.NotifyInitializedAsync();
        using var second = await fixture.ReadAsync();
        Assert.AreEqual("initialized", second.RootElement.GetProperty("method").GetString());
    }

    [TestMethod]
    public async Task PartialWriteFailure_ClosesConnectionBeforeAnyOtherFrame()
    {
        var output = new PartialWriteStream();
        await using var fixture = new ConnectionFixture(serverInput: output);
        await Assert.ThrowsAsync<IOException>(() => fixture.Client.AccountReadAsync(new()));
        await Assert.ThrowsAsync<IOException>(() => fixture.Client.NotifyInitializedAsync());
        Assert.AreEqual(1, output.WriteAttempts);
    }

    [TestMethod]
    public async Task CancellationWhileWaitingForWriteGate_DoesNotSendAnotherFrame()
    {
        var output = new BlockedWriteStream();
        await using var fixture = new ConnectionFixture(serverInput: output);
        var first = fixture.Client.AccountReadAsync(new());
        await output.Started.Task.WithinAsync(TestTime.Seconds(5));
        using var cancellation = new CancellationTokenSource();
        var second = fixture.Client.AccountReadAsync(new(), cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => second);
        output.Release.TrySetResult();
        using var firstFrame = await fixture.ReadAsync();
        Assert.AreEqual(1L, firstFrame.RootElement.GetProperty("id").GetInt64());
        await fixture.SendAsync("""{"id":1,"result":{"requiresOpenaiAuth":false}}""");
        Assert.IsFalse((await first.WithinAsync(TestTime.Seconds(5))).RequiresOpenaiAuth);
        Assert.AreEqual(1, output.WriteAttempts);
    }

    [TestMethod]
    public async Task UnsupportedRequest_DoesNotBlockReaderBehindAnActiveWrite()
    {
        var output = new BlockedWriteStream();
        await using var fixture = new ConnectionFixture(serverInput: output);
        var call = fixture.Client.AccountReadAsync(new());
        await output.Started.Task.WithinAsync(TestTime.Seconds(5));
        await fixture.SendAsync("""{"id":"future","method":"future/request","params":{}}""");
        await fixture.SendAsync("""{"method":"future/event","params":{"value":42}}""");
        var message = (CodexUnknownNotification)await fixture.Client.Messages.ReadAsync().AsTask().WithinAsync(TestTime.Seconds(5));
        Assert.AreEqual(42, message.Parameters.GetProperty("value").GetInt32());
        await fixture.SendAsync("""{"id":1,"result":{"requiresOpenaiAuth":false}}""");
        output.Release.TrySetResult();
        Assert.IsFalse((await call.WithinAsync(TestTime.Seconds(5))).RequiresOpenaiAuth);
        using var original = await fixture.ReadAsync();
        using var rejection = await fixture.ReadAsync();
        Assert.AreEqual("future", rejection.RootElement.GetProperty("id").GetString());
        Assert.AreEqual(-32601L, rejection.RootElement.GetProperty("error").GetProperty("code").GetInt64());
    }

    [TestMethod]
    public async Task OversizedOutgoingFrame_FailsOnlyItsCall_AndRemovesPendingState()
    {
        await using var fixture = new ConnectionFixture(new() { MaximumFrameBytes = 96, LeaveOpen = true });
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => fixture.Client.ThreadStartAsync(new() { BaseInstructions = new string('x', 200) }));
        Assert.AreEqual(0, fixture.Client.PendingCount);
        var call = fixture.Client.AccountReadAsync(new());
        using var frame = await fixture.ReadAsync();
        Assert.AreEqual("account/read", frame.RootElement.GetProperty("method").GetString());
        await fixture.SendAsync($"{{\"id\":{frame.RootElement.GetProperty("id")},\"result\":{{\"requiresOpenaiAuth\":false}}}}");
        Assert.IsFalse((await call.WithinAsync(TestTime.Seconds(5))).RequiresOpenaiAuth);
    }

    [TestMethod]
    public async Task Utf8FragmentsAndUnterminatedFinalFrame_AreReadCorrectly()
    {
        await using var fixture = new ConnectionFixture();
        var call = fixture.Client.AccountReadAsync(new());
        var bytes = Encoding.UTF8.GetBytes("\r\n{\"method\":\"future/event\",\"params\":{\"text\":\"é\"}}\r\n");
        var split = Array.IndexOf(bytes, (byte)0xc3) + 1;
        await fixture.ServerOutput.WriteAsync(bytes.AsMemory(0, split));
        await fixture.ServerOutput.WriteAsync(bytes.AsMemory(split));
        var message = (CodexUnknownNotification)await fixture.Client.Messages.ReadAsync().AsTask().WithinAsync(TestTime.Seconds(5));
        Assert.AreEqual("é", message.Parameters.GetProperty("text").GetString());
        await fixture.ServerOutput.WriteAsync(Encoding.UTF8.GetBytes("{\"id\":1,\"result\":{\"requiresOpenaiAuth\":false}}"));
        fixture.ServerOutput.Complete();
        Assert.IsFalse((await call.WithinAsync(TestTime.Seconds(5))).RequiresOpenaiAuth);
    }

    [TestMethod]
    public async Task Disposal_FailsPendingAndIsIdempotent()
    {
        await using var fixture = new ConnectionFixture();
        var pending = fixture.Client.AccountReadAsync(new());
        await fixture.Client.DisposeAsync();
        await fixture.Client.DisposeAsync();
        await Assert.ThrowsAsync<IOException>(() => pending);
        Assert.IsTrue(fixture.ServerOutput.CanRead);
    }
}

internal sealed class ConnectionFixture : IAsyncDisposable
{
    private readonly StreamReader _requests;
    internal FrameStream ServerOutput { get; } = new();
    internal FrameStream ServerInput { get; }
    internal CodexClient Client { get; }
    internal ConnectionFixture(CodexClientOptions? options = null, FrameStream? serverInput = null)
    {
        ServerInput = serverInput ?? new();
        Client = new(ServerOutput, ServerInput, options ?? new() { LeaveOpen = true });
        _requests = new(ServerInput, Encoding.UTF8, leaveOpen: true);
    }
    internal async Task<JsonDocument> ReadAsync() => JsonDocument.Parse((await _requests.ReadLineAsync().WithinAsync(TestTime.Seconds(5)))!);
    internal Task SendAsync(string frame) => ServerOutput.WriteAsync(Encoding.UTF8.GetBytes(frame + "\n")).AsTask();
    public async ValueTask DisposeAsync() { await Client.DisposeAsync(); _requests.Dispose(); ServerOutput.Complete(); ServerInput.Complete(); }
}

internal class FrameStream : Stream
{
    private readonly Channel<byte[]> _buffers = Channel.CreateUnbounded<byte[]>();
    private byte[]? _current;
    private int _offset;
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
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => _buffers.Writer.WriteAsync(buffer.ToArray(), cancellationToken);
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

internal sealed class InterceptedStream(Action<ReadOnlyMemory<byte>, CancellationToken> beforeWrite) : FrameStream
{
    internal int WriteAttempts { get; private set; }
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        WriteAttempts++;
        beforeWrite(buffer, cancellationToken);
        return base.WriteAsync(buffer, cancellationToken);
    }
}

internal sealed class PartialWriteStream : FrameStream
{
    internal int WriteAttempts { get; private set; }
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        WriteAttempts++;
        await base.WriteAsync(buffer[..(buffer.Length / 2)], cancellationToken);
        throw new IOException("partial write");
    }
}

internal sealed class BlockedWriteStream : FrameStream
{
    internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal int WriteAttempts { get; private set; }
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        WriteAttempts++;
        if (WriteAttempts == 1) { Started.TrySetResult(); await Release.Task.WaitAsync(cancellationToken); }
        await base.WriteAsync(buffer, cancellationToken);
    }
}
