using CodeAlta.Codex;

namespace CodeAlta.Agent.Codex;

internal static class CodexConnectionFactory
{
    internal static async Task<CodexClient> ConnectAsync(CodexModelProviderRuntimeOptions options, string? directory, CancellationToken token, bool harness = false, AgentProcessEnvironment? environment = null, bool allowChildren = true)
    {
        ValidateProfile(options);
        var process = options.ResolveLaunchAsync is { } resolve
            ? await resolve(directory, environment, token).ConfigureAwait(false)
            : new CodexProcessOptions { ExecutablePath = ResolveExecutable(options.Command), CodexHome = options.CodexHome, WorkingDirectory = directory };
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

    internal static string ResolveExecutable(string? command)
    {
        command = string.IsNullOrWhiteSpace(command) ? "codex" : command.Trim();
        if (Path.IsPathFullyQualified(command) || command.Contains(Path.DirectorySeparatorChar) || command.Contains(Path.AltDirectorySeparatorChar))
        {
            var absolute = Path.GetFullPath(command);
            if (File.Exists(absolute)) return absolute;
        }
        else
        {
            foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            {
                if (string.IsNullOrWhiteSpace(directory)) continue;
                var candidate = Path.Combine(directory, command + (OperatingSystem.IsWindows() && !command.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? ".exe" : ""));
                if (File.Exists(candidate)) return Path.GetFullPath(candidate);
            }
        }
        throw new InvalidOperationException("Codex was not found. Install Codex CLI 0.180.0 and configure its native executable path.");
    }
}
