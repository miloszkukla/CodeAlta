using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodeAlta.Core.IO;

namespace CodeAlta.Core.Storage;

/// <summary>A writer's exclusive lock, backed by an operating-system handle or a conditional document.</summary>
/// <remarks>
/// A document lock has no time-based takeover. A disconnected writer could still resume. The acquiring
/// process holds an exclusive temporary file with a random value whose digest identifies the lock.
/// Only a process that can open that exact file exclusively and verify its contents may recover an
/// abandoned lock. If the machine or file is gone, an operator must verify the owner has stopped before
/// removing the document. Neither a matching process ID nor a machine name proves ownership.
/// </remarks>
public sealed class ProfileLock : IDisposable, IAsyncDisposable
{
    private static readonly TimeSpan Retry = TimeSpan.FromMilliseconds(50);
    private static readonly ConcurrentDictionary<string, byte> Active = new(StringComparer.Ordinal);
    private IDisposable? _held;

    private ProfileLock(IDisposable held) => _held = held;

    /// <summary>Acquires the lock of a shared writer, waiting up to the timeout.</summary>
    public static ProfileLock Acquire(string path, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (Remote(path, out var key) is not { } store)
            return new ProfileLock(LockFile.Acquire(path, timeout, cancellationToken));
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryAcquireDocument(store, key) is { } held) return held;
            CheckTimeout(started, timeout, path);
            Thread.Sleep(Retry);
        }
    }

    /// <summary>Acquires the lock of a shared writer, waiting until cancellation.</summary>
    public static ValueTask<ProfileLock> AcquireAsync(string path, CancellationToken cancellationToken)
        => AcquireAsync(path, Timeout.InfiniteTimeSpan, cancellationToken);

    /// <summary>Acquires the lock of a shared writer, waiting up to the timeout.</summary>
    public static async ValueTask<ProfileLock> AcquireAsync(string path, TimeSpan timeout, CancellationToken cancellationToken = default,
        string? resourcePath = null)
    {
        if (Remote(path, out var key, resourcePath) is not { } store)
            return new ProfileLock(await LockFile.AcquireAsync(path, timeout, cancellationToken).ConfigureAwait(false));
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryAcquireDocument(store, key) is { } held) return held;
            CheckTimeout(started, timeout, path);
            await Task.Delay(Retry, cancellationToken).ConfigureAwait(false);
        }
    }

    private static void CheckTimeout(long started, TimeSpan timeout, string path)
    {
        if (timeout != Timeout.InfiniteTimeSpan && Stopwatch.GetElapsedTime(started) >= timeout)
            throw new TimeoutException($"Another writer holds the profile lock '{path}'.");
    }

    // Only the protected item selects remote storage. A lock on a machine resource can share a
    // directory with documents, e.g. a package installer or a local service in the profile root.
    private static IProfileDocuments? Remote(string path, out string key, string? resourcePath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        key = full;
        var resource = resourcePath ?? (full.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) ? full[..^5] : full);
        if (ProfileDocuments.RegisteredRoot(resource) is not { } root) return null;

        // A writer may move or delete the protected folder while holding this lock. Keep it
        // outside that subtree, under the same name on hosts with different physical roots.
        var name = Path.GetRelativePath(root, full).Replace(Path.DirectorySeparatorChar, '/');
        if (Path.IsPathRooted(name) || name == ".." || name.StartsWith("../", StringComparison.Ordinal))
            throw new ArgumentException("The writer lock must belong to the same storage root.", nameof(path));
        if (OperatingSystem.IsWindows()) name = name.ToLowerInvariant();
        var id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name)));
        key = Path.Combine(root, ".locks", "writers", id + ".json");
        return ProfileDocuments.For(key) ?? throw new IOException("The document provider does not cover writer locks.");
    }

    /// <summary>Takes a second, shared instance lock after local process admission. Returns null for a local profile.</summary>
    public static ProfileLock? AcquireInstance(string stateRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stateRoot);
        var key = Path.Combine(Path.GetFullPath(stateRoot), ".locks", "instance.json");
        if (ProfileDocuments.For(key) is not { } store) return null;
        return TryAcquireDocument(store, key) ?? throw new ProfileInUseException();
    }

    /// <summary>Takes ownership of a storage session, locking its instance until just before the provider closes.</summary>
    public static IDisposable OwnInstance(IProfileStorageSession session, string stateRoot)
    {
        ArgumentNullException.ThrowIfNull(session);
        try
        {
            if (AcquireInstance(stateRoot) is { } held) return new Instance(session, held);
            if (session.Documents is not null) throw new IOException("The document provider does not cover the instance lock.");
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    private sealed class Instance(IProfileStorageSession session, ProfileLock held) : IDisposable
    {
        public void Dispose()
        {
            try { held.Dispose(); }
            finally { session.Dispose(); }
        }
    }

    /// <summary>Conditionally acquires one named document. The optional JSON value identifies the holder to readers.</summary>
    public static ProfileLock? TryAcquireDocument(IProfileDocuments store, string path, byte[]? holder = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var previous = store.Get(path);
        var abandoned = previous is null ? null : AbandonedWitness(previous);
        if (previous is not null && abandoned is null) return null;

        var proof = RandomNumberGenerator.GetBytes(32);
        var digest = Convert.ToHexString(SHA256.HashData(proof));
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("witness", digest);
            json.WriteNumber("pid", Environment.ProcessId);
            json.WriteString("acquiredUtc", DateTimeOffset.UtcNow);
            if (holder is not null)
            {
                json.WritePropertyName("holder");
                json.WriteRawValue(holder);
            }
            json.WriteEndObject();
        }

        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var witness = new FileStream(WitnessPath(digest), options);
        var attempted = false;
        Active[digest] = 0;
        try
        {
            witness.Write(proof);
            witness.Flush();
            attempted = true;
            var version = store.Commit([new(path, buffer.ToArray(), previous?.Version ?? "", Json: true)])[0];
            if (string.IsNullOrEmpty(version)) throw new IOException("The lock was committed without an ownership version.");
            if (abandoned is not null) TryDelete(abandoned);
            return new ProfileLock(new DocumentOwner(store, path, version, witness, digest));
        }
        catch (ProfileConflictException)
        {
            Active.TryRemove(digest, out _);
            witness.Dispose();
            TryDelete(witness.Name);
            return null;
        }
        catch
        {
            // A lost response may follow a successful commit. Keep the closed witness for recovery.
            Active.TryRemove(digest, out _);
            witness.Dispose();
            if (!attempted) TryDelete(witness.Name);
            throw;
        }
    }

    /// <summary>Whether this machine has positive evidence that a former document owner released its handle.</summary>
    public static bool IsAbandoned(ProfileDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return AbandonedWitness(document) is not null;
    }

    private static string WitnessPath(string digest) => Path.Combine(Path.GetTempPath(), "codealta-lock-" + digest);

    private static string? AbandonedWitness(ProfileDocument document)
    {
        try
        {
            using var json = JsonDocument.Parse(document.Content);
            if (json.RootElement.ValueKind != JsonValueKind.Object
                || !json.RootElement.TryGetProperty("pid", out var pid) || pid.ValueKind != JsonValueKind.Number || !pid.TryGetInt32(out var id) || id <= 0
                || !json.RootElement.TryGetProperty("acquiredUtc", out var acquired) || acquired.ValueKind != JsonValueKind.String || !acquired.TryGetDateTimeOffset(out _)
                || !json.RootElement.TryGetProperty("witness", out var element) || element.ValueKind != JsonValueKind.String || element.GetString() is not { Length: 64 } digest
                || !digest.All(char.IsAsciiHexDigit)) return null;
            // Even a copy of the exact proof must not displace a live owner after a temp-file
            // replacement. Locally we also know which handles have been explicitly released.
            if (Active.ContainsKey(digest)) return null;
            var path = WitnessPath(digest);
            using var probe = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            Span<byte> proof = stackalloc byte[32];
            if (probe.Length != proof.Length) return null;
            probe.ReadExactly(proof);
            if (Convert.ToHexString(SHA256.HashData(proof)) != digest) return null;
            if (id == Environment.ProcessId) return path;
            try
            {
                using var owner = Process.GetProcessById(id);
                return owner.HasExited ? path : null;
            }
            catch (ArgumentException) { return path; } // The recorded process no longer exists.
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException
            or InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private sealed class DocumentOwner(IProfileDocuments store, string path, string version, FileStream witness, string digest) : IDisposable
    {
        public void Dispose()
        {
            // Never delete a replacement. A transport failure leaves the witness for a later acquisition.
            try { store.Commit([new(path, null, version)]); }
            catch (ProfileConflictException) { }
            finally
            {
                Active.TryRemove(digest, out _);
                witness.Dispose();
            }
            TryDelete(witness.Name);
        }
    }

    /// <summary>Releases only this acquisition. Repeated calls do nothing.</summary>
    public void Dispose() => Interlocked.Exchange(ref _held, null)?.Dispose();

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        var held = Interlocked.Exchange(ref _held, null);
        if (held is IAsyncDisposable asyncHeld) return asyncHeld.DisposeAsync();
        held?.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>Another host holds the selected profile instance.</summary>
public sealed class ProfileInUseException() : IOException("Another CodeAlta instance holds the shared profile.");
