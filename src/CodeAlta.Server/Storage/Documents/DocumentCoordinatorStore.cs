using System.Diagnostics;
using System.Runtime.CompilerServices;
using CodeAlta.Core.Storage;

namespace CodeAlta.Server.Storage.Documents;

internal sealed partial class DocumentCoordinatorStore(CoordinatorDocuments database, CoordinatorStoreOptions options) : IServerStore
{
    private const string ClientSecretPurpose = "sign_in.company_client_secret";
    private const string ServerHeadersPurpose = "telemetry.server_headers";
    private readonly SemaphoreSlim _writer = new(1, 1);
    private int _queued;
    private volatile bool _ready;
    private volatile bool _disposed;
    public int WriteQueueDepth => Volatile.Read(ref _queued);

    public ValueTask InitializeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
        database.Initialize(options.ReadOnly);
        _ready = true;
        return ValueTask.CompletedTask;
    }

    public Task BackupAsync(string destinationPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
        database.CopyTo(destinationPath);
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        await _writer.WaitAsync().ConfigureAwait(false);
        _writer.Release();
    }

    private ValueTask<T> Read<T>(Func<CoordinatorTransaction, T> action, CancellationToken token, [CallerMemberName] string operation = "")
        => Run(action, false, token, operation);

    private ValueTask<T> Write<T>(Func<CoordinatorTransaction, T> action, CancellationToken token, [CallerMemberName] string operation = "")
        => Run(action, true, token, operation);

    private async ValueTask Write(Action<CoordinatorTransaction> action, CancellationToken token, [CallerMemberName] string operation = "")
        => await Run(tx => { action(tx); return true; }, true, token, operation).ConfigureAwait(false);

    private async ValueTask<T> Run<T>(Func<CoordinatorTransaction, T> action, bool write, CancellationToken token, string operation)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_ready) throw new InvalidOperationException("The store is not initialized.");
        if (write && options.ReadOnly) throw new InvalidOperationException("The store is read only.");
        var started = Stopwatch.GetTimestamp();
        if (write)
        {
            Interlocked.Increment(ref _queued);
            try { await _writer.WaitAsync(token).ConfigureAwait(false); }
            finally { Interlocked.Decrement(ref _queued); }
        }

        var failed = true;
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(_disposed, this);
                var head = database.Store.Get(database.HeadPath) ?? throw new InvalidDataException("Missing coordinator head.");
                var tx = new CoordinatorTransaction(database, head, options.TimeProvider);
                try
                {
                    var value = action(tx);
                    token.ThrowIfCancellationRequested();
                    tx.Complete(write);
                    failed = false;
                    return value;
                }
                catch (ProfileConflictException) when (attempt < 7)
                {
                    // Another coordinator committed. Re-evaluate the entire decision on fresh data.
                }
            }
        }
        finally
        {
            if (write) _writer.Release();
            options.ObserveOperation?.Invoke(operation[..^5], Stopwatch.GetElapsedTime(started), failed);
        }
    }

    private string? Seal(string? value, string purpose, string organizationId)
        => value is null ? null : (options.Sealer ?? throw new InvalidOperationException("No server secret sealer.")).Seal(value, purpose, organizationId);

    private string? Unseal(string? value, string purpose, string organizationId)
        => options.Sealer?.Unseal(value, purpose, organizationId);

    private static string IdsDetails(string name, IReadOnlyList<string> ids)
    {
        using var buffer = new MemoryStream();
        using (var writer = new System.Text.Json.Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartArray(name);
            foreach (var id in ids) writer.WriteStringValue(id);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }
}
