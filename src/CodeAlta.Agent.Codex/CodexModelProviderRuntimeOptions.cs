using CodeAlta.Codex;

namespace CodeAlta.Agent.Codex;

/// <summary>Options for sessions run by the user's Codex app-server. Codex owns its credentials.</summary>
public sealed class CodexModelProviderRuntimeOptions
{
    /// <summary>The configured provider identity.</summary>
    public required string ProviderKey { get; init; }
    /// <summary>The display name; the provider key is used when omitted.</summary>
    public string? DisplayName { get; init; }
    /// <summary>The executable name or path; otherwise Codex is resolved on PATH.</summary>
    public string? Command { get; init; }
    /// <summary>An optional isolated Codex profile directory.</summary>
    public string? CodexHome { get; init; }
    /// <summary>The default model.</summary>
    public string? DefaultModelId { get; init; }
    /// <summary>An optional single model instead of the discovered catalog.</summary>
    public string? SingleModelId { get; init; }
    /// <summary>An optional regular expression filtering discovered models.</summary>
    public string? ModelsIncludeRegex { get; init; }
    /// <summary>The default reasoning effort.</summary>
    public AgentReasoningEffort? DefaultReasoningEffort { get; init; }
    /// <summary>Whether this provider is enabled.</summary>
    public bool IsEnabled { get; init; } = true;
    /// <summary>Whether this provider is the default.</summary>
    public bool IsDefault { get; init; }
    /// <summary>Whether model selectors sort by name.</summary>
    public bool SortModels { get; init; }
    /// <summary>The deadline for native control requests.</summary>
    public TimeSpan ControlTimeout { get; init; } = TimeSpan.FromSeconds(30);
    internal Func<CodexProcessOptions, CancellationToken, Task<CodexClient>>? Connect { get; init; }
}
