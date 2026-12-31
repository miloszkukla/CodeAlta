using CodeAlta.Agent.Runtime;
using CodeAlta.Agent.Runtime.Images;
using CodeAlta.Orchestration.Runtime;
using SkiaSharp;

namespace CodeAlta.Desktop.Native;

internal sealed partial class NativeSessions
{
    // Match the desktop composer's input contract. The runtime validates these again, saves private
    // session copies, converts documents, and enforces the model and project policy at send time.
    internal static async Task<IReadOnlyList<OwnedPromptImage>> ReadAttachmentsAsync(IReadOnlyList<string> paths, CancellationToken token)
    {
        if (paths.Count > 64) throw new ArgumentException("Choose up to 64 attachments per prompt.", nameof(paths));
        var files = new List<OwnedPromptImage>();
        var remaining = 64L * 1024 * 1024;
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            var name = Path.GetFileName(path);
            if (name.Length > 80) throw new ArgumentException("Attachment names must be at most 80 characters.", nameof(paths));
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var length = stream.Length;
            if (length <= 0 || length > AgentAttachedFiles.MaximumBytes || length > remaining)
                throw new InvalidDataException($"Choose nonempty files up to {AgentAttachedFiles.MaximumBytes / 1024 / 1024} MB each and 64 MB in total.");
            var bytes = new byte[(int)length];
            await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
            var type = AgentAttachedFiles.FindMediaType(bytes, name);
            if (type.StartsWith("image/", StringComparison.Ordinal))
            {
                if (!AgentImagePreparation.TryPrepare(bytes, AgentImageLimits.Default, out var prepared, out var error))
                    throw new InvalidDataException(error);
                using var bitmap = SKBitmap.Decode(prepared.Bytes) ?? throw new InvalidDataException("Unable to decode the attached image.");
                using var surface = SKSurface.Create(new SKImageInfo(bitmap.Width, bitmap.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
                surface.Canvas.DrawBitmap(bitmap, 0, 0, SKSamplingOptions.Default);
                using var image = surface.Snapshot();
                using var png = image.Encode(SKEncodedImageFormat.Png, 100);
                bytes = png.ToArray();
                type = "image/png";
            }
            remaining -= bytes.Length;
            if (remaining < 0) throw new InvalidDataException("The prepared attachments exceed 64 MB.");
            files.Add(new(name, type, Convert.ToBase64String(bytes)));
        }
        return files;
    }
}
