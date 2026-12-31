using System.Collections.Frozen;
using System.Text.Json;

namespace CodeAlta.Agent.OpenAI;

/// <summary>
/// Determines whether a Responses turn can be used for a prompt suggestion. This never filters the answer itself.
/// A provider flag, a block or malformed moderation data always suppresses the suggestion.
/// </summary>
public sealed class OpenAIPromptPredictionModerationPolicy
{
    internal static readonly OpenAIPromptPredictionModerationPolicy Default = new();

    private readonly FrozenSet<string>? _promptLabels;
    private readonly FrozenSet<string>? _generationLabels;
    private readonly FrozenDictionary<string, double>? _promptScores;

    /// <summary>Creates a policy with exact, case-sensitive provider label and score names.</summary>
    /// <param name="blockedPromptLabels">Prompt labels to suppress. Null matches all labels, an empty list matches none.</param>
    /// <param name="blockedGenerationLabels">Generated answer labels to suppress. Null matches all labels, an empty list matches none.</param>
    /// <param name="promptScoreThresholds">Inclusive thresholds for named prompt scores. By default no score alone suppresses a suggestion.</param>
    /// <exception cref="ArgumentOutOfRangeException">A score threshold is not finite.</exception>
    public OpenAIPromptPredictionModerationPolicy(IEnumerable<string>? blockedPromptLabels = null,
        IEnumerable<string>? blockedGenerationLabels = null, IReadOnlyDictionary<string, double>? promptScoreThresholds = null)
    {
        _promptLabels = blockedPromptLabels?.ToFrozenSet(StringComparer.Ordinal);
        _generationLabels = blockedGenerationLabels?.ToFrozenSet(StringComparer.Ordinal);
        _promptScores = promptScoreThresholds?.ToFrozenDictionary(StringComparer.Ordinal);
        if (_promptScores?.Values.Any(static value => !double.IsFinite(value)) == true)
            throw new ArgumentOutOfRangeException(nameof(promptScoreThresholds));
    }

    internal bool Suppresses(string? metadata)
    {
        if (string.IsNullOrEmpty(metadata)) return false;
        // The protocol bounds the raw JSON. A truncated document cannot establish a safe decision.
        if (metadata.Length > 4096) return true;
        try
        {
            using var json = JsonDocument.Parse(metadata, new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false });
            var root = json.RootElement;
            if (Blocked(root)) return true;
            if (root.EnumerateObject().Any() && !root.TryGetProperty("prompt", out _) && !root.TryGetProperty("generation", out _)
                && !root.TryGetProperty("flagged", out _) && !root.TryGetProperty("blocked", out _)) return true;
            return SuppressSource(root, "prompt", _promptLabels, _promptScores)
                || SuppressSource(root, "generation", _generationLabels, null);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException)
        {
            // Invalid JSON or escaped text must never interrupt the foreground answer.
            return true;
        }
    }

    private static bool Blocked(JsonElement item) => item.ValueKind != JsonValueKind.Object
        || item.TryGetProperty("flagged", out var flagged) && flagged.ValueKind != JsonValueKind.False
        || item.TryGetProperty("blocked", out var blocked) && blocked.ValueKind != JsonValueKind.False;

    private static bool SuppressSource(JsonElement root, string source, FrozenSet<string>? labels,
        FrozenDictionary<string, double>? thresholds)
    {
        if (!root.TryGetProperty(source, out var map)) return false;
        if (map.ValueKind != JsonValueKind.Object) return true;
        foreach (var entry in map.EnumerateObject())
        {
            if (Blocked(entry.Value) || !entry.Value.TryGetProperty("outputs", out var outputs) || outputs.ValueKind != JsonValueKind.Array)
                return true;
            foreach (var output in outputs.EnumerateArray())
            {
                if (Blocked(output) || !output.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
                    return true;
                foreach (var result in results.EnumerateArray())
                    if (SuppressResult(result, labels, thresholds)) return true;
            }
        }
        return false;
    }

    private static bool SuppressResult(JsonElement result, FrozenSet<string>? labels, FrozenDictionary<string, double>? thresholds)
    {
        if (Blocked(result)) return true;
        if (result.TryGetProperty("labels", out var reported))
        {
            if (reported.ValueKind != JsonValueKind.Array) return true;
            foreach (var label in reported.EnumerateArray())
            {
                if (label.ValueKind != JsonValueKind.String) return true;
                var name = label.GetString();
                if (string.IsNullOrWhiteSpace(name) || labels is null || labels.Contains(name)) return true;
            }
        }
        if (result.TryGetProperty("_modapi_scores", out var scores))
        {
            if (scores.ValueKind != JsonValueKind.Object) return true;
            foreach (var score in scores.EnumerateObject())
            {
                if (score.Value.ValueKind != JsonValueKind.Number || !score.Value.TryGetDouble(out var value) || !double.IsFinite(value)
                    || thresholds is not null && thresholds.TryGetValue(score.Name, out var threshold) && value >= threshold) return true;
            }
        }
        return false;
    }
}
