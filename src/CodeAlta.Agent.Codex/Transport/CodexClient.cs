using System.Threading.Channels;

namespace CodeAlta.Codex;

/// <summary>A typed client for Codex app-server's JSONL protocol. It does not run CodeAlta's agent loop.</summary>
public sealed partial class CodexClient : IAsyncDisposable
{
    private readonly CodexConnection _connection;
    private readonly CodexProcess? _process;
    private readonly object _disposeGate = new();
    private Task? _disposeTask;

    /// <summary>Connects supplied server-output and server-input streams; call InitializeAsync then NotifyInitializedAsync before other calls.</summary>
    /// <exception cref="ArgumentNullException">A required argument is null.</exception>
    /// <exception cref="ArgumentException">A stream does not support the required operation.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A connection limit is invalid.</exception>
    public CodexClient(Stream serverOutput, Stream serverInput, CodexClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(serverOutput);
        ArgumentNullException.ThrowIfNull(serverInput);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        if (!serverOutput.CanRead || !serverInput.CanWrite) throw new ArgumentException("App-server output must be readable and input must be writable.");
        _connection = new(serverOutput, serverInput, options);
    }
    private CodexClient(CodexProcess process, CodexClientOptions options) : this(process.Output, process.Input, options with { LeaveOpen = false }) => _process = process;

    /// <summary>The incoming typed notifications and server requests. Drain continuously; queue overflow closes the connection.</summary>
    public ChannelReader<CodexServerMessage> Messages => _connection.Messages;
    /// <summary>Whether the protocol connection failed or was disposed; this does not acknowledge process termination.</summary>
    public bool IsClosed => _connection.IsClosed;
    internal int PendingCount => _connection.PendingCount;
    internal int? OwnedProcessId => _process?.Id;
    internal void CaptureOwnedDescendants() => _process?.CaptureOwnedDescendants();

    /// <summary>Starts an owned app-server process and completes initialize/initialized without starting a coding turn.</summary>
    /// <exception cref="ArgumentNullException">A required argument is null.</exception>
    /// <exception cref="ArgumentException">The executable path is invalid.</exception>
    /// <exception cref="IOException">The process or connection fails.</exception>
    /// <exception cref="CodexRpcException">Initialization is rejected.</exception>
    /// <exception cref="TimeoutException">Initialization exceeds its deadline.</exception>
    /// <exception cref="OperationCanceledException">Initialization is canceled.</exception>
    /// <exception cref="AggregateException">Initialization fails and owned cleanup also fails.</exception>
    public static async Task<CodexClient> ConnectAsync(CodexProcessOptions processOptions, CodexClientOptions clientOptions, InitializeParams initialization, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(processOptions);
        ArgumentNullException.ThrowIfNull(clientOptions);
        ArgumentNullException.ThrowIfNull(initialization);
        clientOptions.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        var process = new CodexProcess(processOptions);
        var client = new CodexClient(process, clientOptions);
        try
        {
            await client.InitializeAsync(initialization, cancellationToken).ConfigureAwait(false);
            await client.NotifyInitializedAsync(cancellationToken).ConfigureAwait(false);
            return client;
        }
        catch (Exception failure)
        {
            try { await client.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanup) { throw new AggregateException("Codex initialization and owned cleanup failed.", failure, cleanup); }
            throw;
        }
    }

    /// <summary>Terminates the owned process tree, if any, before closing its connection. Concurrent callers join the same cleanup.</summary>
    /// <remarks>A failed owned process join retains its handles and connection; a later explicit disposal retries cleanup.</remarks>
    /// <exception cref="IOException">Owned process cleanup cannot complete within its bounded joins.</exception>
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
        // Closing stdin first lets the CLI exit and reparent native commands before the tree kill.
        // A failed process join retains its handles and connection for an explicit cleanup retry.
        if (_process is not null) await _process.DisposeAsync().ConfigureAwait(false);
        await _connection.DisposeAsync().ConfigureAwait(false);
    }
}
