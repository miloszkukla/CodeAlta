using CodeAlta.Codex;
using CodeAlta.CodexAppServer;

namespace CodeAlta.Agent.Codex;

internal static class CodexConnectionFactory
{
    internal static async Task<CodexClient> ConnectAsync(CodexModelProviderRuntimeOptions options, string? directory, CancellationToken token,
        bool harness = false, AgentProcessEnvironment? environment = null, bool allowChildren = true, bool accountProbe = false)
    {
        ValidateProfile(options);
        var process = options.ResolveLaunchAsync is { } resolve
            ? await resolve(directory, environment, token).ConfigureAwait(false)
            : CreateProcess(options, directory);
        if (accountProbe)
        {
            // An account probe uses the selected profile, never a key or database inherited
            // from the host. A launcher may supply its own explicit overrides.
            var variables = new Dictionary<string, string?>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            {
                ["OPENAI_API_KEY"] = null, ["CODEX_API_KEY"] = null, ["CODEX_SQLITE_HOME"] = null,
            };
            if (process.Environment is { } configured)
                foreach (var (name, value) in configured) variables[name] = value;
            process = process with { Environment = variables };
        }
        process = process with { EnableMultiAgentV2 = harness && allowChildren, DisableAgents = harness && !allowChildren };
        if (options.Connect is { } connect) return await connect(process, token).ConfigureAwait(false);
        return await CodexClient.ConnectAsync(process,
            new() { RequestTimeout = options.ControlTimeout },
            new() { ClientInfo = new() { Name = "codealta", Title = "CodeAlta", Version = typeof(CodexConnectionFactory).Assembly.GetName().Version?.ToString() ?? "1.0" }, Capabilities = new() { ExperimentalApi = true } }, token).ConfigureAwait(false);
    }

    internal static void ValidateProfile(CodexModelProviderRuntimeOptions options)
    {
        if (options.CodexHome is { } home && !Path.IsPathFullyQualified(home))
            throw new ArgumentException("The Codex profile directory must be an absolute path.", nameof(options));
    }

    private static CodexProcessOptions CreateProcess(CodexModelProviderRuntimeOptions options, string? directory)
    {
        var command = ResolveExecutable(options.Command);
        return new CodexProcessOptions
        {
            ExecutablePath = command.FileName, Arguments = command.StartArguments,
            CodexHome = options.CodexHome, WorkingDirectory = directory,
        };
    }

    internal static CodexAppServerCommand ResolveExecutable(string? command)
        => CodexAppServerCommand.FromUserCommand(string.IsNullOrWhiteSpace(command) ? "codex" : command, nativeMode: true)
            ?? throw new InvalidOperationException("Codex was not found. Install Codex CLI 0.180.0 and configure its native executable path.");
}
