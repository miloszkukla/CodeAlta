using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodeAlta.Core.IO;
using CodeAlta.Core.Storage;

namespace CodeAlta.Storage;

internal sealed class RavenDbProfileStorage(Func<string, string?> getVariable, bool server) : IProfileStorage
{
    public IProfileStorageSession Open(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        var url = getVariable("CODEALTA_RAVENDB_URL");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || address.UserInfo.Length != 0
            || address.Query.Length != 0 || address.Fragment.Length != 0
            || !(address.Scheme == "https" || address.Scheme == "http" && address.IsLoopback))
            throw new IOException("Set CODEALTA_RAVENDB_URL to an HTTPS server URL or a loopback HTTP URL without credentials.");

        var database = getVariable("CODEALTA_RAVENDB_DATABASE");
        if (!IsName(database)) throw new IOException("Set CODEALTA_RAVENDB_DATABASE to the name of an existing database.");
        var endpoint = new Uri(address.AbsoluteUri.TrimEnd('/') + "/databases/" + database + "/");
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var profile = getVariable("CODEALTA_RAVENDB_PROFILE") ?? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root)));
        if (!IsName(profile)) throw new IOException("Invalid CODEALTA_RAVENDB_PROFILE. Use letters, numbers, dots, underscores or hyphens.");
        var certificate = getVariable("CODEALTA_RAVENDB_CERTIFICATE");
        if (certificate is not null && address.Scheme != "https")
            throw new IOException("A RavenDB client certificate requires HTTPS.");

        var work = Path.Combine(root, ".codealta-storage");
        var sessions = new List<Session>();
        try
        {
            Add((server ? "server/" : "profile/") + profile.ToLowerInvariant(), new ProfileFiles(root, server), work);
            // Never take a path from a restored project catalog as authority to read or overwrite a repository.
            var projects = server ? null : getVariable("CODEALTA_RAVENDB_PROJECTS");
            if (!string.IsNullOrWhiteSpace(projects))
            {
                var visited = new HashSet<string>(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase) { root };
                foreach (var directory in projects.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!Path.IsPathFullyQualified(directory) || !Directory.Exists(directory))
                        throw new ProfileStorageFailure("CODEALTA_RAVENDB_PROJECTS requires absolute paths to existing project directories.");
                    var path = Path.GetFullPath(Path.Combine(directory, ".alta"));
                    if (!visited.Add(path)) continue;
                    var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)));
                    Add("project/" + id, new ProfileFiles(path, server: false, project: true), Path.Combine(work, id));
                }
            }
            return sessions.Count == 1 ? sessions[0] : new SessionGroup(sessions);
        }
        catch (Exception exception)
        {
            foreach (var session in sessions) session.Close(flush: false);
            // The profile can hold prompts, tool data and private keys. Never forward a server response or file content.
            if (exception is ProfileStorageFailure) throw;
            throw new IOException("Cannot open the RavenDB profile. Check connectivity, the certificate, database and working directory.");
        }

        void Add(string id, ProfileFiles files, string scratch)
        {
            // Child processes inherit the environment. Keep the password itself out of it.
            var passwordFile = getVariable("CODEALTA_RAVENDB_CERTIFICATE_PASSWORD_FILE");
            var password = certificate is null || passwordFile is null ? null : File.ReadAllText(passwordFile).TrimEnd('\r', '\n');
            var documents = new RavenDbDocuments(endpoint, id, certificate, password);
            try { sessions.Add(new Session(documents, files, scratch)); }
            catch
            {
                documents.Dispose();
                throw;
            }
        }
    }

    private sealed class SessionGroup(List<Session> sessions) : IProfileStorageSession
    {
        public void Flush()
        {
            foreach (var session in sessions) session.Flush();
        }

        public void Dispose()
        {
            IOException? failure = null;
            foreach (var session in sessions)
            {
                try { session.Dispose(); }
                catch (IOException exception) { failure ??= exception; }
            }
            if (failure is not null) throw failure;
        }
    }

    private static bool IsName(string? name)
        => name is { Length: > 0 and <= 128 } and not ("." or "..")
           && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private sealed class Session : IProfileStorageSession
    {
        private readonly RavenDbDocuments _documents;
        private readonly ProfileFiles _files;
        private readonly string _work;
        private readonly string _marker;
        private readonly PeriodicTimer _timer;
        private readonly Task _loop;
        private Manifest? _manifest;
        private int _disposed;

        internal Session(RavenDbDocuments documents, ProfileFiles files, string work)
        {
            _documents = documents;
            _files = files;
            _work = work;
            _marker = Path.Combine(_work, "revision.json");
            ProfileFiles.CheckLinks(_work);
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(_work);
            else Directory.CreateDirectory(_work, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            using (Acquire())
            {
                var copy = ReadMarker();
                _manifest = _documents.Load();
                if (copy is not null) Verify(copy);
                if (_manifest is null) Save();
                else if (copy is null || _manifest.Files.Count > 0 && !_files.Enumerate().Any())
                {
                    if (copy is null && _files.Enumerate().Any()) throw ProfileStorageFailure.Conflict();
                    // A marker authorizes the next checkpoint to publish deletions. Until every file has
                    // been moved into place, a partial restore must look like an unrecognized working copy.
                    if (copy is not null) File.Delete(_marker);
                    new ProfileCheckpoint(_files, _documents, _work).Restore(_manifest);
                    Mark(_manifest.Revision);
                }
            }

            _timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
            _loop = RunAsync();
        }

        // Several hosts (including an isolated CLI or a developer instance) may share this working copy.
        // Serialize only checkpoints, never journal writers. Another directory is guarded by the change vector.
        private FileStream Acquire()
        {
            var path = Path.Combine(_work, "storage.lock");
            ProfileFiles.CheckLinks(path);
            return LockFile.Acquire(path, TimeSpan.FromMinutes(5));
        }

        private WorkingCopy? ReadMarker()
        {
            ProfileFiles.CheckLinks(_marker);
            if (SafeFile.ReadAllBytes(_marker) is not { } bytes) return null;
            return JsonSerializer.Deserialize(bytes, StorageJson.Default.WorkingCopy) ?? throw new InvalidDataException();
        }

        private void Mark(Guid revision, Guid? pending = null)
            => SafeFile.WriteAllBytesWithoutGap(_marker, JsonSerializer.SerializeToUtf8Bytes(
                new WorkingCopy(_documents.Identity, revision, pending), StorageJson.Default.WorkingCopy));

        private void Verify(WorkingCopy copy)
        {
            var revision = _manifest?.Revision ?? Guid.Empty;
            if (copy.Identity != _documents.Identity || (copy.Revision != revision && copy.Pending != revision))
                throw ProfileStorageFailure.Conflict();
            // If the process died after sending the batch, either the previous or the proposed revision can be current.
            if (copy.Pending.HasValue) Mark(revision);
        }

        private void Save()
        {
            var checkpoint = new ProfileCheckpoint(_files, _documents, _work);
            var next = checkpoint.Commit(_manifest, pending => Mark(_manifest?.Revision ?? Guid.Empty, pending));
            if (next is null) return;
            Mark(next.Revision);
            _manifest = next;
        }

        public void Flush()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            FlushCore();
        }

        private void FlushCore()
        {
            try
            {
                using var held = Acquire();
                var copy = ReadMarker() ?? throw ProfileStorageFailure.Conflict();
                if (copy.Revision != _manifest?.Revision || copy.Pending.HasValue) _manifest = _documents.Load();
                Verify(copy);
                Save();
            }
            catch (Exception exception) when (exception is not ProfileStorageFailure)
            {
                throw new IOException("Cannot save the RavenDB profile. The working files are still local. Check connectivity and file permissions.");
            }
        }

        private async Task RunAsync()
        {
            while (await _timer.WaitForNextTickAsync().ConfigureAwait(false))
            {
                try { FlushCore(); }
                catch (IOException failure)
                {
                    // A file may still be open for writing. Retry on the next pass and surface failed final saves to the host.
                    Trace.TraceWarning(failure.Message);
                }
            }
        }

        public void Dispose() => Close(flush: true);

        internal void Close(bool flush)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _timer.Dispose();
            try
            {
                _loop.GetAwaiter().GetResult();
                if (flush) FlushCore();
            }
            finally { _documents.Dispose(); }
        }
    }
}
