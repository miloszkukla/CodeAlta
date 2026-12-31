using System.Buffers;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;

namespace CodeAlta.Codex;

internal sealed class CodexConnection : IAsyncDisposable
{
    private readonly Stream _input;
    private readonly Stream _output;
    private readonly CodexClientOptions _options;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly Channel<CodexServerMessage> _messages;
    private readonly Channel<(CodexRequestId Id, long Code, string Message)> _rejections;
    private readonly Task _rejector;
    private readonly Task _reader;
    private Exception? _failure;
    private long _nextId;
    private int _disposed;

    internal CodexConnection(Stream input, Stream output, CodexClientOptions options)
    {
        _input = input;
        _output = output;
        _options = options;
        _messages = Channel.CreateBounded<CodexServerMessage>(new BoundedChannelOptions(options.IncomingMessageCapacity) { SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
        _rejections = Channel.CreateBounded<(CodexRequestId Id, long Code, string Message)>(new BoundedChannelOptions(options.IncomingMessageCapacity) { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
        _rejector = RejectRequestsAsync();
        _reader = ReadAsync();
    }
    internal ChannelReader<CodexServerMessage> Messages => _messages.Reader;
    internal bool IsClosed => Volatile.Read(ref _failure) is not null;
    internal int PendingCount => _pending.Count;
    internal T Deserialize<T>(JsonElement element) => element.Deserialize(TypeInfo<T>()) ?? throw new JsonException("A required app-server value is null.");
    private static JsonTypeInfo<T> TypeInfo<T>() => (JsonTypeInfo<T>)(CodexProtocolJsonContext.Default.GetTypeInfo(typeof(T)) ?? throw new InvalidOperationException("Missing generated JSON metadata."));

    internal async Task<TResult> RequestAsync<TParams, TResult>(string method, TParams parameters, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfFailed();
        var id = Interlocked.Increment(ref _nextId);
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = completion;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_options.RequestTimeout);
        try
        {
            ThrowIfFailed();
            await WriteAsync(writer =>
            {
                writer.WriteNumber("id", id);
                writer.WriteString("method", method);
                writer.WritePropertyName("params");
                JsonSerializer.Serialize(writer, parameters, TypeInfo<TParams>());
            }, deadline.Token).ConfigureAwait(false);
            var result = await completion.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
            return Deserialize<TResult>(result);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("The app-server request deadline expired.");
        }
        finally { _pending.TryRemove(id, out _); }
    }

    internal Task NotifyAsync(string method, CancellationToken token) => WriteAsync(writer => writer.WriteString("method", method), token);
    internal Task ReplyAsync<TResult>(CodexRequestId id, TResult result, CancellationToken token) => WriteAsync(writer =>
    {
        writer.WritePropertyName("id"); id.Write(writer);
        writer.WritePropertyName("result"); JsonSerializer.Serialize(writer, result, TypeInfo<TResult>());
    }, token);
    internal Task ErrorAsync(CodexRequestId id, long code, string message, CancellationToken token) => WriteAsync(writer =>
    {
        writer.WritePropertyName("id"); id.Write(writer);
        writer.WriteStartObject("error"); writer.WriteNumber("code", code); writer.WriteString("message", message); writer.WriteEndObject();
    }, token);

    private async Task WriteAsync(Action<Utf8JsonWriter> body, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ThrowIfFailed();
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer)) { writer.WriteStartObject(); body(writer); writer.WriteEndObject(); }
        if (buffer.WrittenCount > _options.MaximumFrameBytes) throw new ArgumentException("The outgoing app-server frame exceeds the configured size limit.");
        buffer.GetSpan(1)[0] = (byte)'\n'; buffer.Advance(1);
        using var admission = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        try { await _writeGate.WaitAsync(admission.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { ThrowIfFailed(); throw; }
        try
        {
            token.ThrowIfCancellationRequested();
            ThrowIfFailed();
            // Caller cancellation cannot split a frame. A failed or timed-out write poisons the connection.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            deadline.CancelAfter(_options.RequestTimeout);
            try
            {
                await _output.WriteAsync(buffer.WrittenMemory, deadline.Token).ConfigureAwait(false);
                await _output.FlushAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
                Fail(new IOException("The app-server frame could not be written completely.", ex));
                ThrowIfFailed();
            }
        }
        finally { _writeGate.Release(); }
    }

    private async Task ReadAsync()
    {
        var bytes = new byte[8192];
        var frame = new ArrayBufferWriter<byte>();
        try
        {
            while (true)
            {
                var count = await _input.ReadAsync(bytes, _lifetime.Token).ConfigureAwait(false);
                if (count == 0)
                {
                    if (frame.WrittenCount != 0) ReadFrame(frame.WrittenMemory);
                    throw new EndOfStreamException("The app-server closed its output.");
                }
                var offset = 0;
                while (offset < count)
                {
                    var newline = Array.IndexOf(bytes, (byte)'\n', offset, count - offset);
                    var length = (newline < 0 ? count : newline) - offset;
                    if ((long)frame.WrittenCount + length > _options.MaximumFrameBytes) throw new IOException("The incoming app-server frame exceeds the configured size limit.");
                    frame.Write(bytes.AsSpan(offset, length));
                    offset += length;
                    if (newline < 0) break;
                    ReadFrame(frame.WrittenMemory);
                    frame.Clear();
                    offset++;
                }
            }
        }
        catch (Exception ex)
        {
            Fail(ex is IOException ? ex : new IOException("The app-server connection failed.", ex));
        }
    }

    private void ReadFrame(ReadOnlyMemory<byte> bytes)
    {
        if (!bytes.IsEmpty && bytes.Span[^1] == '\r') bytes = bytes[..^1];
        if (bytes.IsEmpty) return;
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new JsonException("An app-server frame must be an object.");
        CodexRequestId? id = root.TryGetProperty("id", out var idElement) ? CodexRequestId.Read(idElement) : null;
        if (!root.TryGetProperty("method", out var methodElement))
        {
            if (id is null) throw new JsonException("An app-server response must contain an ID.");
            var hasResult = root.TryGetProperty("result", out var result);
            var hasError = root.TryGetProperty("error", out var error);
            if (hasResult == hasError) throw new JsonException("An app-server response must contain exactly one result or error.");
            var rpcError = hasError ? new CodexRpcException(error.GetProperty("code").GetInt64(), error.GetProperty("message").GetString()!, error.TryGetProperty("data", out var data) ? data.Clone() : null) : null;
            if (id.Value.TryGetNumber(out var number) && _pending.TryRemove(number, out var completion))
            {
                if (rpcError is not null) completion.TrySetException(rpcError);
                else completion.TrySetResult(result.Clone());
            }
            return;
        }
        var method = methodElement.GetString() ?? throw new JsonException("A method must be a string.");
        var parameters = root.TryGetProperty("params", out var value) ? value : JsonDocumentEmpty();
        CodexServerMessage? message;
        try
        {
            message = CodexDispatch.Read(method, parameters, id, this);
            // The shared bindings preserve unknown discriminators. A native turn needs the
            // original payload so the session can stop safely instead of dropping an item.
            if (message is CodexNotification<ItemStartedNotification> start && start.Parameters.Item?.GetType() == typeof(ThreadItem) ||
                message is CodexNotification<ItemCompletedNotification> end && end.Parameters.Item?.GetType() == typeof(ThreadItem) ||
                message is CodexNotification<TurnCompletedNotification> { Parameters.Turn.Status: TurnStatus.UnrecognizedValue })
                message = null;
        }
        catch (JsonException)
        {
            if (id is not null)
            {
                QueueRejection(id.Value, -32602, "The client cannot decode this app-server request's parameters.");
                return;
            }
            // A newer CLI can add variants to a known notification without breaking unrelated calls.
            message = null;
        }
        if (message is null && id is not null)
        {
            QueueRejection(id.Value, -32601, "The client does not support this app-server request.");
            return;
        }
        message ??= new CodexUnknownNotification(method, parameters.Clone());
        if (!_messages.Writer.TryWrite(message)) throw new IOException("The app-server incoming message queue is full.");
    }

    private static JsonElement JsonDocumentEmpty()
    {
        using var document = JsonDocument.Parse("{}");
        return document.RootElement.Clone();
    }
    private void QueueRejection(CodexRequestId id, long code, string message)
    {
        if (!_rejections.Writer.TryWrite((id, code, message))) throw new IOException("The app-server rejection queue is full.");
    }
    private async Task RejectRequestsAsync()
    {
        try
        {
            await foreach (var rejection in _rejections.Reader.ReadAllAsync(_lifetime.Token).ConfigureAwait(false))
                await ErrorAsync(rejection.Id, rejection.Code, rejection.Message, _lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception ex) { Fail(ex is IOException ? ex : new IOException("The app-server connection failed.", ex)); }
    }
    private void ThrowIfFailed()
    {
        if (Volatile.Read(ref _failure) is { } failure) throw new IOException("The app-server connection is closed.", failure);
    }
    private void Fail(Exception failure)
    {
        if (Interlocked.CompareExchange(ref _failure, failure, null) is not null) return;
        _lifetime.Cancel();
        foreach (var completion in _pending.Values) completion.TrySetException(failure);
        _messages.Writer.TryComplete(failure);
        _rejections.Writer.TryComplete(failure);
    }
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Fail(new IOException("The app-server client was disposed."));
        if (!_options.LeaveOpen) { await _input.DisposeAsync().ConfigureAwait(false); await _output.DisposeAsync().ConfigureAwait(false); }
        await _reader.ConfigureAwait(false);
        await _rejector.ConfigureAwait(false);
        // A writer may still be unwinding after lifetime cancellation. Its gate and token remain valid.
    }
}
