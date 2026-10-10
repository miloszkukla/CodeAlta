using CodeAlta.Codex;

namespace CodeAlta.Agent.Codex;

internal static class CodexConnectionFactory
{
    internal static Task<CodexClient> ConnectAsync(CodexModelProviderRuntimeOptions options, string? directory, CancellationToken token, bool harness = false)
    {
        ValidateProfile(options);
        var process = new CodexProcessOptions { ExecutablePath = ResolveExecutable(options.Command), CodexHome = options.CodexHome, WorkingDirectory = directory, EnableMultiAgentV2 = harness };
        return options.Connect is { } connect ? connect(process, token) : CodexClient.ConnectAsync(process,
            new() { RequestTimeout = options.ControlTimeout },
            new() { ClientInfo = new() { Name = "codealta", Title = "CodeAlta", Version = "1.0" }, Capabilities = new() { ExperimentalApi = true } }, token);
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
        throw new InvalidOperationException("Codex was not found. Install Codex CLI 0.162.1 and configure its native executable path.");
    }
}
