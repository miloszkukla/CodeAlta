using CodeAlta.Core.Storage;

namespace CodeAlta.Artifacts;

/// <summary>File or directory metadata for an artifact in the active profile or on disk.</summary>
/// <remarks>Documents have no links. Local entries retain their actual attributes, including broken links.</remarks>
public sealed class ArtifactEntry
{
    private readonly FileSystemInfo? _local;
    private readonly ProfileFileInfo? _document;

    private ArtifactEntry(FileSystemInfo local)
    {
        _local = local;
        FullName = local.FullName;
        IsDirectory = local is DirectoryInfo;
    }

    private ArtifactEntry(string path, bool directory)
    {
        FullName = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        IsDirectory = directory;
        if (!directory) _document = ProfileFile.Stat(FullName);
    }

    private ArtifactEntry(ProfileFileInfo document)
    {
        FullName = document.Path;
        _document = document;
    }

    /// <summary>Looks up a file by its logical or physical path.</summary>
    public static ArtifactEntry File(string path)
        => ProfileFile.IsRemote(path) ? new(path, false) : new(new FileInfo(path));

    /// <summary>Looks up a directory by its logical or physical path.</summary>
    public static ArtifactEntry Directory(string path)
        => ProfileFile.IsRemote(path) ? new(path, true) : new(new DirectoryInfo(path));

    /// <summary>Gets the absolute path.</summary>
    public string FullName { get; }
    /// <summary>Whether this entry represents a folder.</summary>
    public bool IsDirectory { get; }
    /// <summary>Gets the final path component.</summary>
    public string Name => _local?.Name ?? Path.GetFileName(FullName);
    /// <summary>Gets the parent path.</summary>
    public string? DirectoryName => Path.GetDirectoryName(FullName);
    /// <summary>Whether the entry exists.</summary>
    public bool Exists => _local?.Exists ?? (IsDirectory ? ProfileDirectory.Exists(FullName) : _document is not null);
    /// <summary>Gets the local link target, if any.</summary>
    public string? LinkTarget => _local?.LinkTarget;
    /// <summary>Gets attributes for link checks and entry classification.</summary>
    public FileAttributes Attributes => _local?.Attributes ?? (IsDirectory ? FileAttributes.Directory : FileAttributes.Normal);
    /// <summary>Gets the length in bytes for an existing file.</summary>
    public long Length => _local is FileInfo file ? file.Length : _document?.Length ?? throw new FileNotFoundException(null, FullName);
    /// <summary>Gets the modification time for an existing file.</summary>
    public DateTime LastWriteTimeUtc => _local?.LastWriteTimeUtc ?? _document?.LastWriteTimeUtc ?? DateTime.MinValue;

    /// <summary>Enumerates the children of this folder, optionally including descendants.</summary>
    public IEnumerable<ArtifactEntry> Entries(bool recursive = false)
    {
        if (_local is DirectoryInfo directory)
        {
            var entries = recursive
                ? directory.EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.None })
                : directory.EnumerateFileSystemInfos();
            return entries.Select(static item => new ArtifactEntry(item));
        }

        var scope = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        var files = ProfileDirectory.EnumerateMetadata(FullName);
        if (!recursive) files = files.Where(item => Path.GetDirectoryName(item.Path) == FullName);
        return ProfileDirectory.EnumerateDirectories(FullName, "*", scope).Select(Directory)
            .Concat(files.Select(static item => new ArtifactEntry(item)));
    }

    internal void Delete()
    {
        if (_local is DirectoryInfo directory && directory.LinkTarget is null) directory.Delete(recursive: true);
        else if (_local is not null) _local.Delete();
        else if (IsDirectory) ProfileDirectory.Delete(FullName, recursive: true);
        else ProfileFile.Delete(FullName);
    }
}
