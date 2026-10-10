using System.Diagnostics;

namespace CodeAlta.Codex;

/// <summary>Options for an owned Codex app-server process. Credentials remain owned by Codex.</summary>
public sealed record CodexProcessOptions
{
    /// <summary>Absolute path to the executable. Windows callers must supply the native executable rather than a cmd shim.</summary>
    public required string ExecutablePath { get; init; }
    /// <summary>Optional working directory, inherited when omitted.</summary>
    public string? WorkingDirectory { get; init; }
    /// <summary>Optional CODEX_HOME override; the inherited Codex profile is used when omitted.</summary>
    public string? CodexHome { get; init; }
    /// <summary>Enables the native multi-agent features for an owned harness process.</summary>
    public bool EnableMultiAgentV2 { get; init; }
}

internal sealed class CodexProcess : IAsyncDisposable
{
    private readonly Process _process;
    private readonly CancellationTokenSource _drainLifetime = new();
    private readonly Task _drain;
    private int _disposed;

    internal CodexProcess(CodexProcessOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ExecutablePath) || !Path.IsPathFullyQualified(options.ExecutablePath)) throw new ArgumentException("Supply the absolute path to the Codex executable.", nameof(options));
        if (Path.GetExtension(options.ExecutablePath) is ".cmd" or ".bat") throw new ArgumentException("Supply the native Codex executable rather than a command shim.", nameof(options));
        var start = new ProcessStartInfo(options.ExecutablePath) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        if (options.EnableMultiAgentV2)
        {
            start.ArgumentList.Add("-c"); start.ArgumentList.Add("features.multi_agent_v2=true");
            start.ArgumentList.Add("-c"); start.ArgumentList.Add("features.multi_agent_v2_dynamic_tools=true");
        }
        start.ArgumentList.Add("app-server");
        if (options.WorkingDirectory is not null) start.WorkingDirectory = options.WorkingDirectory;
        if (options.CodexHome is not null) start.Environment["CODEX_HOME"] = options.CodexHome;
        _process = new Process { StartInfo = start };
        try { if (!_process.Start()) throw new IOException("The Codex app-server could not be started."); }
        catch (Exception ex) { _process.Dispose(); _drainLifetime.Dispose(); throw new IOException("The Codex app-server could not be started.", ex); }
        _drain = DrainAsync();
    }
    internal Stream Output => _process.StandardOutput.BaseStream;
    internal Stream Input => _process.StandardInput.BaseStream;
    private async Task DrainAsync()
    {
        var buffer = new char[2048];
        try { while (await _process.StandardError.ReadAsync(buffer, _drainLifetime.Token).ConfigureAwait(false) != 0) { } }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
    }
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            if (!_process.HasExited) _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException) { }
        finally
        {
            await _drainLifetime.CancelAsync().ConfigureAwait(false);
            await _drain.ConfigureAwait(false);
            _process.Dispose();
            _drainLifetime.Dispose();
        }
    }
}
