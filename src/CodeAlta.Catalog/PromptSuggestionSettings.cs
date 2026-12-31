using System.Collections.Immutable;
using CodeAlta.Agent;

namespace CodeAlta.Catalog;

/// <summary>How CodeAlta asks for the next prompt when suggestions are enabled.</summary>
public enum PromptSuggestionMode
{
    /// <summary>The model includes the suggestion in its answer.</summary>
    Inline,

    /// <summary>CodeAlta asks for the suggestion in a separate request after the answer.</summary>
    Separate,

    /// <summary>Sample a temporary fork of the current Codex app-server thread.</summary>
    CodexThread,
}

/// <summary>The prompt suggestion choices for one turn, read together from the user's session settings.</summary>
/// <param name="Enabled">Whether the user wants suggestions in the selected mode.</param>
/// <param name="Mode">How to obtain a suggestion.</param>
/// <param name="Model">A model of the session's provider for separate requests, or null to use the session model.</param>
public readonly record struct PromptSuggestionSettings(bool Enabled, PromptSuggestionMode Mode, string? Model)
{
    /// <summary>Suggestions are on by default and use the same request as the answer.</summary>
    public static PromptSuggestionSettings Default { get; } = new(true, PromptSuggestionMode.Inline, null);

    /// <summary>Gets the effort for a separate request. Null uses the provider default.</summary>
    public AgentReasoningEffort? Effort { get; init; }

    /// <summary>Whether to allow a Codex sample to inherit provider-hosted web search from the thread.</summary>
    public bool AllowWebSearch { get; init; }

    /// <summary>Gets the fraction of eligible replies that request a separate suggestion.</summary>
    public double SampleRate { get; init; } = 1;

    /// <summary>Gets the sampling rate on open. Null uses the live rate for imports and disables local deferral.</summary>
    public double? CatchUpSampleRate { get; init; }

    /// <summary>Gets the version of the instructions for separate requests.</summary>
    public int PromptVersion { get; init; } = 1;

    /// <summary>Gets the effort as a configuration value, empty for the default.</summary>
    public string EffortName => CodeAltaConfigStore.FormatReasoningEffort(Effort) ?? "";

    /// <summary>Gets provider-specific model IDs, ordered by provider key.</summary>
    public ImmutableArray<KeyValuePair<string, string>> Models { get; internal init; } = [];

    /// <summary>Gets the sorted model IDs for which a separate request is never made.</summary>
    public ImmutableArray<string> ExcludedModels { get; internal init; } = [];

    /// <summary>Gets the provider override, then the global model, then null for the session model.</summary>
    public string? ModelFor(string providerKey)
    {
        foreach (var (provider, model) in Models.AsSpan())
            if (string.Equals(provider, providerKey, StringComparison.OrdinalIgnoreCase)) return model;
        return Model;
    }

    /// <summary>Whether this model is excluded from separate predictions.</summary>
    public bool IsExcluded(string? model)
        => !string.IsNullOrWhiteSpace(model) && ExcludedModels.AsSpan().Contains(model.Trim(), StringComparer.OrdinalIgnoreCase);

    /// <summary>Compares snapshots by value so rereading an unchanged file keeps in-flight predictions valid.</summary>
    public bool Equals(PromptSuggestionSettings other)
        => Enabled == other.Enabled && Mode == other.Mode && Model == other.Model && Effort == other.Effort && SampleRate.Equals(other.SampleRate)
            && AllowWebSearch == other.AllowWebSearch && CatchUpSampleRate == other.CatchUpSampleRate && PromptVersion == other.PromptVersion
            && Models.AsSpan().SequenceEqual(other.Models.AsSpan(), EqualityComparer<KeyValuePair<string, string>>.Default)
            && ExcludedModels.AsSpan().SequenceEqual(other.ExcludedModels.AsSpan());

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Enabled);
        hash.Add(Mode);
        hash.Add(Model);
        hash.Add(Effort);
        hash.Add(AllowWebSearch);
        hash.Add(SampleRate);
        hash.Add(CatchUpSampleRate);
        hash.Add(PromptVersion);
        foreach (var pair in Models.AsSpan()) hash.Add(pair);
        foreach (var model in ExcludedModels.AsSpan()) hash.Add(model);
        return hash.ToHashCode();
    }

    internal static PromptSuggestionSettings Read(CodeAltaSessionSettingsDocument? sessions)
    {
        if (sessions is null) return Default;
        var enabled = sessions.PromptSuggestions != false;
        // A bad override must never trigger a request using a fallback model or re-enable a disabled switch.
        if (GetError(sessions) is not null) return Default with { Enabled = enabled };
        return new(enabled, ParseMode(sessions.PromptSuggestionMode) ?? PromptSuggestionMode.Inline, sessions.PromptSuggestionModel)
        {
            Effort = CodeAltaConfigStore.ParseReasoningEffort(sessions.PromptSuggestionEffort),
            AllowWebSearch = sessions.PromptSuggestionAllowWebSearch == true,
            SampleRate = sessions.PromptSuggestionSampleRate ?? 1,
            CatchUpSampleRate = sessions.PromptSuggestionCatchUpSampleRate,
            PromptVersion = sessions.PromptSuggestionPromptVersion ?? 1,
            Models = sessions.PromptSuggestionModels is { } models
                ? [.. models.OrderBy(static pair => pair.Key, StringComparer.OrdinalIgnoreCase)] : [],
            ExcludedModels = sessions.PromptSuggestionExcludedModels is { } excluded
                ? [.. excluded.Order(StringComparer.OrdinalIgnoreCase)] : [],
        };
    }

    internal static string? GetError(CodeAltaSessionSettingsDocument sessions)
    {
        if (sessions.PromptSuggestionMode is { } mode && ParseMode(mode) is null)
            return "sessions.prompt_suggestion_mode must be inline, separate or codex_thread.";
        if (GetModelError(sessions.PromptSuggestionModel) is { } modelError) return modelError;
        if (sessions.PromptSuggestionEffort is { } effort && CodeAltaConfigStore.ParseReasoningEffort(effort) is null or AgentReasoningEffort.Persistent)
            return "sessions.prompt_suggestion_effort must be none, minimal, low, medium, high, xhigh or max.";
        if (sessions.PromptSuggestionSampleRate is { } rate && (!double.IsFinite(rate) || rate is < 0 or > 1))
            return "sessions.prompt_suggestion_sample_rate must be a number from 0 to 1.";
        if (sessions.PromptSuggestionCatchUpSampleRate is { } catchUp && (!double.IsFinite(catchUp) || catchUp is < 0 or > 1))
            return "sessions.prompt_suggestion_catch_up_sample_rate must be a number from 0 to 1.";
        if (sessions.PromptSuggestionPromptVersion is not (null or 1 or 2))
            return "sessions.prompt_suggestion_prompt_version must be 1 or 2.";
        if (sessions.PromptSuggestionModels is { } models)
        {
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (provider, model) in models)
            {
                if (!ValidProvider(provider) || !keys.Add(provider))
                    return "sessions.prompt_suggestion_models needs unique provider keys of up to 64 letters, digits, '-' or '_'.";
                if (string.IsNullOrWhiteSpace(model) || GetModelError(model) is not null)
                    return "Each provider in sessions.prompt_suggestion_models needs a valid model ID.";
            }
        }
        if (sessions.PromptSuggestionExcludedModels?.Any(static model => string.IsNullOrWhiteSpace(model) || GetModelError(model) is not null) == true)
            return "sessions.prompt_suggestion_excluded_models must contain valid model IDs.";
        return null;
    }

    internal static bool ValidProvider(string key)
        => key.Length is > 0 and <= 64 && key.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>Reads a mode from the configuration file or a command. An unknown name returns null.</summary>
    public static PromptSuggestionMode? ParseMode(string? mode) => mode?.Trim().ToLowerInvariant() switch
    {
        "inline" => PromptSuggestionMode.Inline,
        "separate" => PromptSuggestionMode.Separate,
        "codex_thread" => PromptSuggestionMode.CodexThread,
        _ => null,
    };

    /// <summary>Gets the name of a mode in the configuration file and commands.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The mode is unknown.</exception>
    public static string NameOf(PromptSuggestionMode mode) => mode switch
    {
        PromptSuggestionMode.Inline => "inline",
        PromptSuggestionMode.Separate => "separate",
        PromptSuggestionMode.CodexThread => "codex_thread",
        _ => throw new ArgumentOutOfRangeException(nameof(mode)),
    };

    /// <summary>Checks a model id against the catalog's limits. A blank choice restores the session model.</summary>
    /// <returns>The problem with the model id, or null when valid.</returns>
    public static string? GetModelError(string? model)
    {
        const string error = "The prompt suggestion model id must have at most 256 characters and no control characters.";
        var id = model.AsSpan().Trim();
        if (id.Length > 256) return error;
        foreach (var character in id)
            if (char.IsControl(character)) return error;
        return null;
    }
}
