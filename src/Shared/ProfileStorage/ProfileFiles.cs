using Microsoft.Data.Sqlite;

namespace CodeAlta.Storage;

/// <summary>The files owned by a profile. Apply the same rules to local discovery and to untrusted remote names.</summary>
internal sealed class ProfileFiles(string root, bool server, bool project = false)
{
    private const string Archive = "saved_statistics_after_deleted_sessions";
    private const string ArchiveMarker = Archive + ".initialized";
    private const string ArchiveDatabase = Archive + "/archives.sqlite3";
    private readonly string _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));

    internal IEnumerable<FileInfo> Enumerate(bool requireRoot = false)
    {
        CheckLinks(_root);
        // A project may have no .alta yet. Its containing checkout must still be available, though:
        // the checkpoint lock lives in the global profile and survives a moved or disconnected checkout.
        if (project && !Directory.Exists(Path.GetDirectoryName(_root)))
            throw new ProfileStorageFailure("A configured project directory is unavailable. Reconnect it before saving to RavenDB.");
        if (!Directory.Exists(_root))
        {
            if (requireRoot) throw new ProfileStorageFailure("The working directory is unavailable. Reconnect it before saving to RavenDB.");
            yield break;
        }

        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(_root));
        while (pending.TryPop(out var directory))
        {
            CheckLinks(directory.FullName);
            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0 || !SafeName(entry.Name)) continue;
                var relative = Relative(entry);
                if (!Includes(relative, entry is DirectoryInfo)) continue;
                if (entry is DirectoryInfo child)
                {
                    if (!Path.Exists(Path.Combine(child.FullName, ".git"))) pending.Push(child);
                }
                else if (entry is FileInfo file) yield return file;
            }
        }
    }

    private string Relative(FileSystemInfo entry)
        => Path.GetRelativePath(_root, entry.FullName).Replace(Path.DirectorySeparatorChar, '/');

    internal string GetRelativePath(FileInfo file)
    {
        var relative = Relative(file);
        _ = GetLocalPath(relative);
        return relative;
    }

    internal string GetLocalPath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || !relativePath.Split('/').All(SafeName) || !Includes(relativePath, false))
            throw new InvalidDataException("This name does not identify a stored CodeAlta file.");

        var full = Path.GetFullPath(relativePath, _root);
        if (Path.GetRelativePath(_root, full).Replace(Path.DirectorySeparatorChar, '/') != relativePath)
            throw new InvalidDataException("The stored file name is not canonical.");
        CheckLinks(full);
        for (var parent = Path.GetDirectoryName(full); parent is not null && parent != _root; parent = Path.GetDirectoryName(parent))
        {
            if (Path.Exists(Path.Combine(parent, ".git"))) throw new InvalidDataException("A profile file enters a Git checkout.");
        }
        return full;
    }

    internal static void CheckLinks(string path)
    {
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("A profile path contains a symbolic link or reparse point.");
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                // A restore may create missing directories. Check their existing ancestors too.
            }
        }
    }

    // Reject drive letters, alternate streams, dot segments, Win32 device aliases and names that would be
    // normalized on another platform. A backslash is never a separator in a stored name.
    private static bool SafeName(string name)
    {
        if (name.Length == 0 || name[^1] is ' ' or '.' || name.AsSpan().ContainsAny("\\<>\"|?*") || name.Any(char.IsControl))
            return false;
        // PromptDraftStore uses scope keys such as "__draft__:global" literally on Unix.
        if (name.Contains(':') && (OperatingSystem.IsWindows() || !name.StartsWith("saved_prompt_", StringComparison.Ordinal))) return false;
        var dot = name.IndexOf('.');
        var stem = (dot < 0 ? name : name[..dot]).TrimEnd().ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
            || stem.Length == 4 && (stem[..3] is "COM" or "LPT") && "0123456789¹²³".Contains(stem[3])) return false;

        return name.ToLowerInvariant() is not (".git" or ".ssh" or ".env" or "node_modules" or "origin.key")
            && Path.GetExtension(name).ToLowerInvariant() is not (".lock" or ".lease" or ".tmp" or ".credential" or ".pfx" or ".pem" or ".key");
    }

    private bool Includes(string relative, bool directory)
    {
        var name = Path.GetFileName(relative);
        ReadOnlySpan<string> parts = relative.Split('/');
        if (server)
        {
            return parts switch
            {
                ["altaserver.sqlite3" or "update.json" or "telemetry.json" or "devtunnel.json" or "instance-id"] => !directory,
                ["backups"] => directory,
                ["backups", _] => !directory && name.EndsWith(".sqlite3", StringComparison.Ordinal),
                _ => false,
            };
        }

        if (project && parts[0] != "plugin-data")
        {
            return parts switch
            {
                ["config.toml" or "mcp.json" or "issues.toml" or "projects.toml" or "tags.yaml"] => !directory,
                ["local"] => directory,
                ["local", "issues.toml"] => !directory,
                ["tasks" or "plans" or "plugins" or "skills" or "prompts" or "rules" or "scripts" or "snippets"
                    or "artifacts" or "scenes", ..] => directory || parts.Length > 1,
                _ => false,
            };
        }

        // Shared resources live at the global root only. The developer instance and isolated CLI have
        // their own instance state, and --dev --isolated uses dev/cli.
        if (parts is ["config.toml" or "AGENTS.md" or "mcp.json" or "scene-trust.json"]) return !directory;
        if (parts is ["external-plugins"]) return directory;
        if (parts is ["external-plugins", "state.json"]) return !directory;
        if (parts is ["projects" or "spaces" or "labels" or "scenes" or "color-schemes" or "agents" or "machines"
            or "prompts" or "skills" or "scripts" or "snippets" or "memory" or "plugins" or "artifacts", ..])
            return directory || parts.Length > 1;

        if (parts is ["dev", ..]) parts = parts[1..];
        if (parts is ["cli", ..]) parts = parts[1..];
        if (parts is ["plugin-data", var plugin, ..])
        {
            // Some plugins keep third-party tool homes, including credentials, alongside plugin state.
            if (!directory && parts.Length == 2) return false;
            return plugin.ToLowerInvariant() switch
            {
                "acp" or "codex-cli" => false,
                "copilot-sdk" => directory || name.StartsWith("model-options.", StringComparison.Ordinal),
                "mobile" when name.StartsWith("alta-attach-", StringComparison.OrdinalIgnoreCase) => false,
                _ => !HasCredentialName(parts[1..]),
            };
        }

        return parts switch
        {
            [] => directory,
            ["ui-state.yaml" or "automations.json" or "work_items.json" or "work_tag_proposals.json" or ArchiveMarker] => !directory,
            ["data"] or ["data", "backups"] or [Archive] => directory,
            ["data", "alta.sqlite3"] or [Archive, "archives.sqlite3"] => !directory,
            ["data", "backups", _] => !directory && name.EndsWith(".sqlite3", StringComparison.Ordinal),
            ["sessions", "traces", ..] => false,
            ["sessions", "leases", ..] => directory || name.EndsWith(".moved", StringComparison.Ordinal),
            ["sessions", "markers", ..] => directory || name.EndsWith(".json", StringComparison.Ordinal),
            ["sessions", ..] => directory || name.EndsWith(".jsonl", StringComparison.Ordinal)
                || relative.Contains(".attachments/", StringComparison.Ordinal),
            ["threads"] or ["fleet"] or ["browser"] => directory,
            ["browser", "downloads" or "files", ..] => directory || parts.Length > 2,
            ["fleet", "assigned-automations.json" or "assigned-automations.toml" or "automation-claims.json" or "automation-policy.json"] => !directory,
            ["threads", "internal", ..] or ["fleet", "moves" or "agents", ..] => directory || parts.Length > 2,
            ["fleet", "session-defaults.json" or "session-worktrees.json" or "session-principals.json" or "fleet-work-sessions.json"
                or "retry-receipts.json" or "held-sends.json" or "scope-providers.json" or "people.json" or "labels.json"
                or "limits.json" or "update.json" or "update-campaign.json" or "telemetry.json"] => !directory,
            ["plugin-data" or "saved_prompts" or "scratchpad" or "reviews" or "browser-tabs" or "codemode", ..] => directory || parts.Length > 1,
            _ => false,
        };
    }

    private static bool HasCredentialName(ReadOnlySpan<string> parts)
    {
        foreach (var part in parts)
        {
            if (part.ToLowerInvariant() is "auth" or "auth.json" or "credentials" or "credentials.json" or "secrets") return true;
        }
        return false;
    }

    internal bool IsDatabase(string relativePath)
    {
        if (server) return relativePath == "altaserver.sqlite3";
        if (relativePath.StartsWith("dev/", StringComparison.Ordinal)) relativePath = relativePath[4..];
        if (relativePath.StartsWith("cli/", StringComparison.Ordinal)) relativePath = relativePath[4..];
        return relativePath is "data/alta.sqlite3" or ArchiveDatabase;
    }

    // The main file alone may be stale in WAL mode. Never upload a live database's journal, WAL or
    // shared memory. The caller supplies a unique destination and removes the snapshot after upload.
    internal static void SnapshotDatabase(FileInfo file, string destination)
    {
        CheckLinks(file.FullName);
        CheckLinks(file.FullName + "-wal");
        CheckLinks(file.FullName + "-shm");
        CheckLinks(file.FullName + "-journal");
        CheckLinks(destination);
        using (File.Open(destination, FileMode.CreateNew, FileAccess.Write)) { }
        using var source = new SqliteConnection(ConnectionString(file.FullName, SqliteOpenMode.ReadOnly));
        using var target = new SqliteConnection(ConnectionString(destination, SqliteOpenMode.ReadWrite));
        source.Open();
        target.Open();
        source.BackupDatabase(target);

        static string ConnectionString(string path, SqliteOpenMode mode)
            => new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = false }.ToString();
    }
}
