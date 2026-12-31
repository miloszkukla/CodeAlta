using System.Text;
using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.Orchestration.Runtime.Memory;

namespace CodeAlta.Orchestration.Runtime;

internal sealed record SessionPredictionEligibility(string ProviderKey, PromptSuggestionSettings Settings, string? EffectiveMode = null) : IPredictionEligibilityPolicy
{
    public bool Allows(AgentSendOptions send, string? permissionMode, bool confidential, bool sandboxed, string? model)
        => PredictionEligibilityPolicy.Default.Allows(send, permissionMode ?? EffectiveMode, confidential, sandboxed, model)
            && Settings is { Enabled: true, Mode: PromptSuggestionMode.Separate or PromptSuggestionMode.CodexThread }
            && !Settings.IsExcluded(model) && !Settings.IsExcluded(Settings.ModelFor(ProviderKey));

    public bool SampleOnOpen() => Settings.CatchUpSampleRate is { } rate && Random.Shared.NextDouble() < rate;

    public PredictionTiming Sample()
    {
        if (Settings.SampleRate >= 1 || Random.Shared.NextDouble() < Settings.SampleRate) return PredictionTiming.Live;
        // Only an explicit catch-up rate can opt a local turn into a later request.
        return Settings.CatchUpSampleRate > 0 ? PredictionTiming.OnOpen : PredictionTiming.Skip;
    }
}

internal interface IPredictionContextProvider
{
    string? GetTranscript(AgentPredictionInput input, AgentSecretMasker? masker = null);
}

internal sealed class TranscriptPredictionContext : IPredictionContextProvider
{
    internal static readonly TranscriptPredictionContext Instance = new();

    public string? GetTranscript(AgentPredictionInput input, AgentSecretMasker? masker = null)
        => input.Messages.LastOrDefault() is { Kind: AgentContentKind.Assistant } answer && answer.RunId == input.RunId
            && input.Messages.LastOrDefault(static message => message.Kind == AgentContentKind.User)?.RunId == input.RunId
            ? Transcript(input.Messages, masker) : null;

    // Limit both the number of messages (at capture) and their text. Give the latest question and answer room
    // even if one of them is a long paste. User event details distinguish typed text from attachments and host notes.
    internal static string? Transcript(IReadOnlyList<AgentContentCompletedEvent> messages, AgentSecretMasker? masker = null)
    {
        const int charsPerMessage = 2048;
        var transcript = new StringBuilder();
        var humanTurn = false;
        AgentRunId? humanRun = null;
        foreach (var message in messages)
        {
            var user = message.Kind == AgentContentKind.User;
            if (user)
            {
                humanRun = message.RunId;
                humanTurn = MemoryTranscriptExtractor.IsHumanUserEvent(message);
            }
            if (!humanTurn || message.RunId != humanRun) continue;
            // Older held Fleet messages predate signed sender provenance. Never promote their
            // attribution or the response to human context, including after a queue is restored.
            if (user && message.Content.StartsWith("[CodeAlta peer-agent message]", StringComparison.Ordinal))
            {
                humanTurn = false;
                continue;
            }
            // The masker's current secrets can include ones unknown when the journal was written.
            // Replace them before truncation, including a secret straddling the cut.
            var text = user ? UserText(message) : message.Content;
            if (masker is not null) text = masker.MaskText(text);
            if (string.IsNullOrWhiteSpace(text))
            {
                if (user) humanTurn = false;
                continue;
            }
            transcript.AppendLine(user ? "User:" : "Assistant:");
            if (text.Length > charsPerMessage)
            {
                var start = text.Length - charsPerMessage;
                if (char.IsLowSurrogate(text[start])) start++;
                transcript.Append('…').AppendLine(text[start..]);
            }
            else transcript.AppendLine(text);
        }

        return humanTurn ? transcript.ToString() : null;
    }

    private static string? UserText(AgentContentCompletedEvent message)
    {
        // The prompt comes after any leading host notes and before attachments. Text attachments and
        // plugin context are also text items, so never concatenate them or fall back to rendered content.
        if (message.Details is not { ValueKind: JsonValueKind.Object } details
            || details.TryGetProperty("isAttachmentOnly", out var onlyAttachments) && onlyAttachments.ValueKind != JsonValueKind.False
            || !details.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return null;
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("$type", out var type)
                || type.ValueKind != JsonValueKind.String) return null;
            if (type.ValueEquals("hostContext")) continue;
            return type.ValueEquals("text") && item.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;
        }

        return null;
    }
}
