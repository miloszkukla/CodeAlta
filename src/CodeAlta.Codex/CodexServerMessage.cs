using System.Text.Json;

namespace CodeAlta.Codex;

/// <summary>A server notification or a server request delivered independently of client responses.</summary>
public abstract class CodexServerMessage
{
    internal CodexServerMessage(string method, JsonElement parameters) { Method = method; RawParameters = parameters.Clone(); }
    /// <summary>The original wire method.</summary>
    public string Method { get; }
    /// <summary>The raw parameters, owned independently of the input frame.</summary>
    public JsonElement RawParameters { get; }
}

/// <summary>A notification with schema-generated parameters.</summary>
/// <typeparam name="TParams">The notification contract.</typeparam>
public sealed class CodexNotification<TParams> : CodexServerMessage
{
    internal CodexNotification(string method, JsonElement raw, TParams parameters) : base(method, raw) => Parameters = parameters;
    /// <summary>The notification's parameters.</summary>
    public TParams Parameters { get; }
}

/// <summary>A notification with an unrecognized method or undecodable contract, retained for forward compatibility.</summary>
public sealed class CodexUnknownNotification : CodexServerMessage
{
    internal CodexUnknownNotification(string method, JsonElement parameters) : base(method, parameters) => Parameters = RawParameters;
    /// <summary>The raw parameters, owned independently of the input frame.</summary>
    public JsonElement Parameters { get; }
}

/// <summary>A server request with a typed, single-use response contract.</summary>
/// <typeparam name="TParams">The request contract.</typeparam>
/// <typeparam name="TResult">The response contract.</typeparam>
public sealed class CodexServerRequest<TParams, TResult> : CodexServerMessage
{
    private readonly CodexConnection _connection;
    private int _answered;
    internal CodexServerRequest(CodexRequestId id, string method, JsonElement raw, TParams parameters, CodexConnection connection) : base(method, raw) { Id = id; Parameters = parameters; _connection = connection; }
    /// <summary>The original request ID, including its numeric or string wire type.</summary>
    public CodexRequestId Id { get; }
    /// <summary>The request's parameters.</summary>
    public TParams Parameters { get; }

    /// <summary>Replies once with the matching response type. Failed writes must not be replayed.</summary>
    /// <exception cref="InvalidOperationException">A reply has already been attempted.</exception>
    /// <exception cref="IOException">The connection fails.</exception>
    /// <exception cref="OperationCanceledException">The caller cancels before the frame starts.</exception>
    public Task ReplyAsync(TResult result, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        cancellationToken.ThrowIfCancellationRequested();
        ClaimReply();
        return _connection.ReplyAsync(Id, result, cancellationToken);
    }

    /// <summary>Rejects the request once with a protocol error.</summary>
    /// <exception cref="InvalidOperationException">A reply has already been attempted.</exception>
    /// <exception cref="IOException">The connection fails.</exception>
    /// <exception cref="OperationCanceledException">The caller cancels before the frame starts.</exception>
    public Task RejectAsync(long code, string message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        cancellationToken.ThrowIfCancellationRequested();
        ClaimReply();
        return _connection.ErrorAsync(Id, code, message, cancellationToken);
    }
    private void ClaimReply()
    {
        if (Interlocked.Exchange(ref _answered, 1) != 0) throw new InvalidOperationException("A reply has already been attempted for this request.");
    }
}
