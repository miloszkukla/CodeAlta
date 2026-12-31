using System.IO.Enumeration;

namespace CodeAlta.Core.Storage;

/// <summary>Directory operations over logical profile names. Local directories keep ordinary OS semantics.</summary>
public static class ProfileDirectory
{
    // Preserve intentionally empty folders without exposing housekeeping records to consumers.
    private const string Marker = ".codealta-folder";

    /// <summary>Tests for a directory or a prefix containing documents.</summary>
    public static bool Exists(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        return ProfileDocuments.For(path) is { } documents
            ? documents.ListMetadata(ProfileDocuments.PrefixOf(path)).Count != 0 : Directory.Exists(path);
    }

    /// <summary>Creates a directory if needed. The names of its ancestors are implicit.</summary>
    public static DirectoryInfo CreateDirectory(string path)
    {
        if (ProfileDocuments.For(path) is not { } documents) return Directory.CreateDirectory(path);
        var marker = Path.Combine(path, Marker);
        if (documents.Stat(marker) is null)
        {
            try { documents.Commit([new(marker, [], "")]); }
            catch (ProfileConflictException) { /* Another creator won. */ }
        }
        return new DirectoryInfo(path);
    }

    /// <summary>Lists files matching the pattern.</summary>
    public static IEnumerable<string> EnumerateFiles(string path, string searchPattern = "*", SearchOption searchOption = SearchOption.TopDirectoryOnly)
        => ProfileDocuments.For(path) is { } documents
            ? Enumerate(documents, path, searchPattern, searchOption == SearchOption.AllDirectories, files: true, directories: false)
            : Directory.EnumerateFiles(path, searchPattern, searchOption);

    /// <summary>Lists files matching the pattern with optional recursion.</summary>
    public static IEnumerable<string> EnumerateFiles(string path, string searchPattern, EnumerationOptions enumerationOptions)
        => ProfileDocuments.For(path) is { } documents
            ? Enumerate(documents, path, searchPattern, enumerationOptions.RecurseSubdirectories, files: true, directories: false, enumerationOptions)
            : Directory.EnumerateFiles(path, searchPattern, enumerationOptions);

    /// <summary>Lists all item names, lengths and timestamps recursively without downloading the contents.</summary>
    public static IEnumerable<ProfileFileInfo> EnumerateMetadata(string path)
    {
        if (ProfileDocuments.For(path) is { } documents)
        {
            foreach (var item in documents.ListMetadata(ProfileDocuments.PrefixOf(path)))
                if (Path.GetFileName(item.Path) != Marker) yield return item;
        }
        else
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                if (ProfileFile.Stat(file) is { } info) yield return info;
        }
    }

    /// <summary>Returns files matching the pattern.</summary>
    public static string[] GetFiles(string path, string searchPattern = "*", SearchOption searchOption = SearchOption.TopDirectoryOnly)
        => EnumerateFiles(path, searchPattern, searchOption).ToArray();

    /// <summary>Lists subdirectories matching the pattern.</summary>
    public static IEnumerable<string> EnumerateDirectories(string path, string searchPattern = "*", SearchOption searchOption = SearchOption.TopDirectoryOnly)
        => ProfileDocuments.For(path) is { } documents
            ? Enumerate(documents, path, searchPattern, searchOption == SearchOption.AllDirectories, files: false, directories: true)
            : Directory.EnumerateDirectories(path, searchPattern, searchOption);

    /// <summary>Lists files and subdirectories matching the pattern.</summary>
    public static IEnumerable<string> EnumerateFileSystemEntries(string path, string searchPattern = "*", SearchOption searchOption = SearchOption.TopDirectoryOnly)
        => ProfileDocuments.For(path) is { } documents
            ? Enumerate(documents, path, searchPattern, searchOption == SearchOption.AllDirectories, files: true, directories: true)
            : Directory.EnumerateFileSystemEntries(path, searchPattern, searchOption);

    private static IEnumerable<string> Enumerate(IProfileDocuments documents, string path, string pattern,
        bool recursive, bool files, bool directories, EnumerationOptions? options = null)
    {
        var prefix = ProfileDocuments.PrefixOf(path);
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var ignoreCase = options?.MatchCasing switch
        {
            MatchCasing.CaseInsensitive => true,
            MatchCasing.CaseSensitive => false,
            _ => OperatingSystem.IsWindows(),
        };
        foreach (var item in documents.ListMetadata(prefix))
        {
            var start = prefix.Length;
            for (var depth = 0; depth <= (options?.MaxRecursionDepth ?? int.MaxValue); depth++)
            {
                var end = item.Path.IndexOf(Path.DirectorySeparatorChar, start);
                if (end < 0)
                {
                    var name = item.Path[start..];
                    if (files && name != Marker && FileSystemName.MatchesSimpleExpression(pattern, name, ignoreCase))
                        yield return item.Path;
                    break;
                }
                if (directories && FileSystemName.MatchesSimpleExpression(pattern, item.Path.AsSpan(start, end - start), ignoreCase)
                    && seen.Add(item.Path[..end])) yield return item.Path[..end];
                if (!recursive) break;
                start = end + 1;
            }
        }
    }

    /// <summary>Deletes a folder and, when requested, its contents in one conditional batch.</summary>
    public static void Delete(string path, bool recursive = false)
    {
        if (ProfileDocuments.For(path) is not { } documents) { Directory.Delete(path, recursive); return; }
        var prefix = ProfileDocuments.PrefixOf(path);
        var entries = documents.ListMetadata(prefix);
        if (!recursive && entries.Any(entry => entry.Path != prefix + Marker)) throw new IOException("The folder is not empty.");
        if (entries.Count != 0) documents.Commit(entries.Select(entry => new ProfileChange(entry.Path, null, entry.Version)).ToArray());
    }

    /// <summary>Moves the contents of a directory atomically within a store.</summary>
    public static void Move(string source, string destination)
    {
        var documents = ProfileDocuments.For(source);
        var target = ProfileDocuments.For(destination);
        if (documents is null && target is null) { Directory.Move(source, destination); return; }
        if (documents is null || documents != target) throw new IOException("An atomic move cannot cross storage providers.");
        var prefix = ProfileDocuments.PrefixOf(source);
        var next = ProfileDocuments.PrefixOf(destination);
        if (next.StartsWith(prefix, ProfileDocuments.Comparison) || Exists(destination)) throw new IOException("Invalid destination.");
        var changes = new List<ProfileChange>();
        foreach (var item in documents.List(prefix))
        {
            changes.Add(new(next + item.Path[prefix.Length..], item.Content, "", ModifiedUtc: item.ModifiedUtc));
            changes.Add(new(item.Path, null, item.Version));
        }
        if (changes.Count == 0) throw new DirectoryNotFoundException();
        documents.Commit(changes);
    }
}
