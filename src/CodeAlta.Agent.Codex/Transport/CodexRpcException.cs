using System.Text.Json;

namespace CodeAlta.Codex;

/// <summary>An error returned by the app-server for a client request.</summary>
public sealed class CodexRpcException : Exception
{
    internal CodexRpcException(long code, string message, JsonElement? details) : base(message) { Code = code; Details = details; }
    /// <summary>The server's error code.</summary>
    public long Code { get; }
    /// <summary>Optional structured error data, owned independently of the input frame.</summary>
    public JsonElement? Details { get; }
}
