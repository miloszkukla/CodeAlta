using System.Globalization;
using CodeAlta.Core.Storage;

namespace CodeAlta.NativeEngines;

// Package identity comes from the pinned release, never from a remote filename or URL. Installers
// may consume gigabytes, so keep both upload and materialization bounded to a single part.
internal sealed class PinnedPackageStore(IProfileDocuments documents, string folder, PinnedFile file)
{
    internal const int PartSize = 4 * 1024 * 1024;
    private readonly string _complete = Path.Combine(folder, "complete");

    internal static PinnedPackageStore? For(string destination, PinnedFile file)
    {
        if (file.Sha256 is not { Length: 64 } digest || !digest.All(char.IsAsciiHexDigitLower) || file.Size < 0
            || ProfileDocuments.NativeFor(destination)?.PackageRoot is not { } root) return null;
        var path = Path.Combine(root, "v1", digest);
        var documents = ProfileDocuments.For(path) ?? throw new IOException("Package storage is unavailable.");
        return new(documents, path, file);
    }

    private string Part(long offset) => Path.Combine(folder, (offset / PartSize).ToString("D8", CultureInfo.InvariantCulture) + ".bin");

    internal async Task<bool> RestoreAsync(string final, IPinnedDownloadProgress progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (documents.Stat(_complete) is null) return false;
        var temp = final + "." + Guid.NewGuid().ToString("N") + ".download";
        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                for (long offset = 0; offset < file.Size; offset += PartSize)
                {
                    token.ThrowIfCancellationRequested();
                    var part = documents.Get(Part(offset));
                    if (part is null || part.Content.Length != Math.Min(PartSize, file.Size - offset))
                        throw new PinnedDownloadException("checksum");
                    await output.WriteAsync(part.Content, token).ConfigureAwait(false);
                    progress.Received(part.Content.Length);
                }
            }

            // The database and its metadata are never the trust anchor for an executable.
            progress.Checking(file);
            if (!await PinnedDownloader.VerifyAsync(temp, file, token).ConfigureAwait(false))
                throw new PinnedDownloadException("checksum");
            File.Move(temp, final, overwrite: true);
            return true;
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    internal async Task PublishAsync(string verified, CancellationToken token)
    {
        await using var input = new FileStream(verified, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        for (long offset = 0; offset < file.Size; offset += PartSize)
        {
            var bytes = new byte[(int)Math.Min(PartSize, file.Size - offset)];
            await input.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
            Create(Part(offset), bytes);
        }
        token.ThrowIfCancellationRequested();
        Create(_complete, System.Text.Encoding.ASCII.GetBytes(file.Size.ToString(CultureInfo.InvariantCulture)));
    }

    private void Create(string id, byte[] bytes)
    {
        try { documents.Commit([new(id, bytes, "")]); }
        catch (ProfileConflictException)
        {
            // A second installer or a retry after interruption can reuse identical immutable parts.
            if (documents.Get(id) is not { } existing || !existing.Content.AsSpan().SequenceEqual(bytes))
                throw new PinnedDownloadException("checksum");
        }
    }
}
