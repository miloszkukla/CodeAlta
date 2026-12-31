using System.Diagnostics;
using CodeAlta.Core.Processes;

namespace CodeAlta.Codex;

/// <summary>Options for an owned Codex app-server process. Credentials remain owned by Codex.</summary>
public sealed record CodexProcessOptions
{
    /// <summary>Absolute path to the executable. Windows callers must supply the native executable rather than a cmd shim.</summary>
    public required string ExecutablePath { get; init; }
    /// <summary>Arguments for the CLI or standalone app-server.</summary>
    public IReadOnlyList<string> Arguments { get; init; } = ["app-server"];
    /// <summary>Environment overrides supplied by the provider.</summary>
    public IReadOnlyDictionary<string, string?>? Environment { get; init; }
    /// <summary>Optional working directory, inherited when omitted.</summary>
    public string? WorkingDirectory { get; init; }
    /// <summary>Optional CODEX_HOME override; the inherited Codex profile is used when omitted.</summary>
    public string? CodexHome { get; init; }
    /// <summary>Enables the native multi-agent features for an owned harness process.</summary>
    public bool EnableMultiAgentV2 { get; init; }
    /// <summary>Prevent native delegation when the host forbids child sessions.</summary>
    internal bool DisableAgents { get; init; }
}

internal sealed class CodexProcess : IAsyncDisposable
{
    private readonly ChildProcess _process;
    private readonly CodexLinuxProcessTree? _linuxTree;
    private readonly CancellationTokenSource _drainLifetime = new();
    private readonly Task _drain;
    private readonly object _disposeGate = new();
    private Task? _disposeTask;

    internal CodexProcess(CodexProcessOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ExecutablePath) || !Path.IsPathFullyQualified(options.ExecutablePath)) throw new ArgumentException("Supply the absolute path to the Codex executable.", nameof(options));
        if (options.ExecutablePath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || options.ExecutablePath.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Supply the native Codex executable rather than a command shim.", nameof(options));
        var start = new ProcessStartInfo(options.ExecutablePath) { UseShellExecute = false, CreateNoWindow = true };
        if (options.DisableAgents)
        {
            start.ArgumentList.Add("-c"); start.ArgumentList.Add("agents.enabled=false");
            start.ArgumentList.Add("-c"); start.ArgumentList.Add("features.multi_agent_v2=false");
        }
        else if (options.EnableMultiAgentV2)
        {
            start.ArgumentList.Add("-c"); start.ArgumentList.Add("features.multi_agent_v2=true");
            start.ArgumentList.Add("-c"); start.ArgumentList.Add("features.multi_agent_v2_dynamic_tools=true");
        }
        foreach (var argument in options.Arguments) start.ArgumentList.Add(argument);
        if (options.Environment is { } environment)
        {
            foreach (var (key, value) in environment)
            {
                if (value is null) start.Environment.Remove(key);
                else start.Environment[key] = value;
            }
        }
        if (options.WorkingDirectory is not null) start.WorkingDirectory = options.WorkingDirectory;
        if (options.CodexHome is not null) start.Environment["CODEX_HOME"] = options.CodexHome;
        ChildProcess? child = null;
        try
        {
            if (OperatingSystem.IsLinux()) CodexLinuxProcessTree.ValidateSupport();
            child = ChildProcess.Start(start, ChildProcessStreams.All);
            if (OperatingSystem.IsLinux()) _linuxTree = new(child.Id);
            _process = child;
        }
        catch (Exception ex)
        {
            child?.Kill();
            child?.Dispose();
            _drainLifetime.Dispose();
            throw new IOException("The Codex app-server could not be started.", ex);
        }
        _drain = DrainAsync();
    }
    internal Stream Output => _process.StandardOutput.BaseStream;
    internal Stream Input => _process.StandardInput.BaseStream;
    internal int Id => _process.Id;
    internal void CaptureOwnedDescendants() => _linuxTree?.CaptureDescendants();
    private async Task DrainAsync()
    {
        var buffer = new char[2048];
        try { while (await _process.StandardError.ReadAsync(buffer, _drainLifetime.Token).ConfigureAwait(false) != 0) { } }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
    }
    public ValueTask DisposeAsync()
    {
        lock (_disposeGate)
        {
            if (_disposeTask is null || _disposeTask.IsFaulted || _disposeTask.IsCanceled) _disposeTask = DisposeOwnedAsync();
            return new(_disposeTask);
        }
    }
    private async Task DisposeOwnedAsync()
    {
        var failures = new List<Exception>();
        try
        {
            if (_linuxTree is not null)
            {
                try { _linuxTree.CaptureDescendants(); }
                catch (IOException ex) { failures.Add(ex); }
                await _linuxTree.TerminateAsync().ConfigureAwait(false);
            }
            else if (!_process.HasExited)
            {
                // A failed tree kill must keep the owner's lease until cleanup can be retried.
                _process.Process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException or AggregateException or IOException) { failures.Add(ex); }
        // Join the root independently even when a descendant signal or observation failed.
        try { await _process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch (Exception ex) { failures.Add(ex); }
        if (failures.Count != 0) throw new IOException("The owned Codex process cleanup did not complete successfully.", new AggregateException(failures));
        await _drainLifetime.CancelAsync().ConfigureAwait(false);
        try { await _drain.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch (Exception ex) { throw new IOException("The owned Codex stderr reader did not join.", ex); }
        _process.Dispose();
        _linuxTree?.Dispose();
        _drainLifetime.Dispose();
    }
}
