namespace CodeAlta.Catalog;

/// <summary>How CodeAlta asks for the next prompt when suggestions are enabled.</summary>
public enum PromptSuggestionMode
{
    /// <summary>The model includes the suggestion in its answer.</summary>
    Inline,

    /// <summary>CodeAlta asks for the suggestion in a separate request after the answer.</summary>
    Separate,
}

/// <summary>The prompt suggestion choices for one turn, read together from the user's session settings.</summary>
/// <param name="Enabled">Whether the user wants suggestions in either mode.</param>
/// <param name="Mode">How to obtain a suggestion.</param>
/// <param name="Model">A model of the session's provider for separate requests, or null to use the session model.</param>
public readonly record struct PromptSuggestionSettings(bool Enabled, PromptSuggestionMode Mode, string? Model)
{
    /// <summary>Suggestions are on by default and use the same request as the answer.</summary>
    public static PromptSuggestionSettings Default { get; } = new(true, PromptSuggestionMode.Inline, null);

    /// <summary>Reads a mode from the configuration file or a command. An unknown name returns null.</summary>
    public static PromptSuggestionMode? ParseMode(string? mode) => mode?.Trim().ToLowerInvariant() switch
    {
        "inline" => PromptSuggestionMode.Inline,
        "separate" => PromptSuggestionMode.Separate,
        _ => null,
    };

    /// <summary>Gets the name of a mode in the configuration file and commands.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The mode is unknown.</exception>
    public static string NameOf(PromptSuggestionMode mode) => mode switch
    {
        PromptSuggestionMode.Inline => "inline",
        PromptSuggestionMode.Separate => "separate",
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
