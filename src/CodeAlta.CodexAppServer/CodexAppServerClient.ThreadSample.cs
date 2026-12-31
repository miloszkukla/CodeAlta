using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodeAlta.CodexAppServer;

/// <summary>One response from an ephemeral fork. Text is null for a tool attempt or a response without text.</summary>
public sealed record CodexThreadSample(string? SourceTurnId, string? ResponseId, string? Text,
    long? InputTokens, long? CachedInputTokens, long? OutputTokens);

// Experimental methods are absent from the stable generated protocol. See the pinned
// codex-rs/app-server-protocol/src/protocol/v2/thread_sample.rs.
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(CodexThreadSample))]
[JsonSerializable(typeof(JsonElement))]
internal sealed partial class ThreadSampleJsonContext : JsonSerializerContext;

public sealed partial class CodexAppServerClient
{
    /// <summary>Asks for one model response on a private fork of the latest finished turn.</summary>
    /// <param name="threadId">The loaded source thread.</param>
    /// <param name="expectedTurnId">Its latest turn, as identified by the app-server.</param>
    /// <param name="prompt">Text to give only to the sample.</param>
    /// <param name="model">An optional model override.</param>
    /// <param name="effort">An optional reasoning effort.</param>
    /// <param name="cancellationToken">Stops the sample without interrupting the source thread.</param>
    /// <returns>The final response and any reported token counts.</returns>
    /// <exception cref="CodexJsonRpcException">The server refused the sample.</exception>
    /// <exception cref="CodexConnectionClosedException">The source process closed.</exception>
    /// <exception cref="TimeoutException">The request timed out.</exception>
    public Task<CodexThreadSample> ThreadSampleAsync(string threadId, string expectedTurnId, string prompt, string? model,
        string? effort, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedTurnId);
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        return SendCoreAsync("thread/sample", writer =>
        {
            writer.WriteStartObject("params");
            writer.WriteString("threadId", threadId);
            writer.WriteString("expectedTurnId", expectedTurnId);
            writer.WriteString("prompt", prompt);
            writer.WriteString("threadSource", "composer_predictions");
            writer.WriteString("turnTrigger", "composer_predictions");
            if (model is not null) writer.WriteString("model", model);
            if (effort is not null) writer.WriteString("effort", effort);
            writer.WriteBoolean("disableMcp", true);
            writer.WriteBoolean("interruptOnCancel", true);
            writer.WriteEndObject();
        }, ThreadSampleJsonContext.Default.CodexThreadSample, cancellationToken, CancelSampleAsync);
    }

    private async Task CancelSampleAsync(long requestId)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await SendCoreAsync("thread/sample/cancel", writer =>
            {
                writer.WriteStartObject("params");
                writer.WriteNumber("requestId", requestId);
                writer.WriteEndObject();
            }, ThreadSampleJsonContext.Default.JsonElement, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is CodexConnectionClosedException or CodexJsonRpcException or TimeoutException
            or OperationCanceledException or ObjectDisposedException or JsonException)
        {
            // Preserve the original cancellation or timeout. Never interrupt the parent turn.
        }
    }
}
