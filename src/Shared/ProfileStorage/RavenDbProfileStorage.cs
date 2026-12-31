using System.Security.Cryptography;
using System.Text;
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

        var session = new Session();
        try
        {
            var keyFile = getVariable("CODEALTA_RAVENDB_KEY_FILE");
            var protection = string.IsNullOrEmpty(keyFile) ? null : new RavenDbProtection(keyFile);
            if (protection is not null) session.Own(protection);
            var nativeRoot = getVariable("CODEALTA_RAVENDB_NATIVE_ROOT");
            if (nativeRoot is not null && !Path.IsPathFullyQualified(nativeRoot))
                throw new IOException("CODEALTA_RAVENDB_NATIVE_ROOT must be an absolute directory path.");
            var passwordFile = getVariable("CODEALTA_RAVENDB_CERTIFICATE_PASSWORD_FILE");
            var password = certificate is null || passwordFile is null ? null : File.ReadAllText(passwordFile).TrimEnd('\r', '\n');
            Add(root, (server ? "server/" : "profile/") + profile.ToLowerInvariant(), server ? ServerItem : ProfileItem);
            // Repository metadata is opt-in. The server cannot direct a client to open an arbitrary project.
            var projects = server ? null : getVariable("CODEALTA_RAVENDB_PROJECTS");
            if (!string.IsNullOrWhiteSpace(projects))
            {
                var visited = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal) { root };
                foreach (var directory in projects.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!Path.IsPathFullyQualified(directory) || !Directory.Exists(directory))
                        throw new IOException("CODEALTA_RAVENDB_PROJECTS requires absolute paths to existing project directories.");
                    var path = Path.GetFullPath(Path.Combine(directory, ".alta"));
                    if (!visited.Add(path)) continue;
                    Add(path, "project/" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path))), ProjectItem);
                }
            }
            return session;

            void Add(string path, string name, Func<string, bool> includes)
            {
                bool Managed(string relative)
                {
                    if (relative == RavenDbProtection.Marker) return true;
                    if (relative == ".locks" || relative.StartsWith(".locks/", StringComparison.Ordinal)) return true;
                    if (Local(relative)) return false;
                    if (RavenDbProtection.Required(relative, server)) return protection is not null;
                    return includes(relative);
                }
                var documents = new RavenDbDocuments(endpoint, name, path, certificate, password, Managed,
                    protection, server, nativeRoot, new[] { keyFile, certificate, passwordFile }.OfType<string>().Where(f => f.Length > 0));
                if (path == root) session.Documents = documents;
                session.Own(documents);
                documents.CheckDatabase();
                session.Own(ProfileDocuments.Register(path, documents, Managed));
            }
        }
        catch (Exception exception)
        {
            session.Dispose();
            if (exception is IOException) throw;
            throw new IOException("Cannot open the RavenDB profile. Check the URL, certificate and database.");
        }
    }

    private static bool IsName(string? name)
        => name is { Length: > 0 and <= 128 } and not ("." or "..")
           && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    // Lock handles used by native programs remain physical. Cross-client ownership is independent.
    private static bool Local(string path)
        => (!path.Contains(".attachments/", StringComparison.Ordinal)
               && !path.StartsWith("artifacts/", StringComparison.Ordinal)
               && !path.StartsWith("skills/", StringComparison.Ordinal)
               && (path.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".lease", StringComparison.OrdinalIgnoreCase)));

    private static bool ServerItem(string path)
        => !Local(path) && path.Split('/')[0] is "logs" or "altaserver.sqlite3" or "coordinator" or "backups"
            or "devtunnel.json" or "instance-id" or ".codealta-folder";

    private static bool ProjectItem(string path)
    {
        if (Local(path)) return false;
        var parts = path.Split('/');
        return parts[0] switch
        {
            "plugin-data" => PluginState(parts),
            "local" => parts.Length == 1 || parts[1] is "issues.toml" or ".codealta-folder",
            "config.toml" or "mcp.json" or "issues.toml" or "projects.toml" or "tags.yaml" or "tasks" or "plans"
                or "skills" or "prompts" or "rules" or "scripts" or "snippets" or "artifacts" or "scenes"
                or ".codealta-folder" => true,
            _ => false,
        };
    }

    private static bool PluginState(ReadOnlySpan<string> parts)
    {
        if (parts.Length < 2) return true;
        var plugin = parts[1].StartsWith("builtin_", StringComparison.Ordinal) ? parts[1][8..] : parts[1];
        if (plugin is "acp" or "codex-cli" or "artifact-drives" or "pseudonymizer") return false;
        if (plugin == "copilot-sdk" && parts.Length > 2) return parts[^1] == ".codealta-folder" || parts[^1].StartsWith("model-options.", StringComparison.Ordinal);
        if (plugin == "mobile" && (parts[^1] == "mobile-access.json" || parts[^1].StartsWith("alta-attach-", StringComparison.Ordinal))) return false;
        foreach (var part in parts[1..])
            if (part.ToLowerInvariant() is "auth" or "auth.json" or "credentials" or "credentials.json" or "secrets") return false;
        return true;
    }

    private static bool ProfileItem(string path)
    {
        if (Local(path)) return false;
        ReadOnlySpan<string> parts = path.Split('/');
        if (path.StartsWith("AGENTS.md.", StringComparison.Ordinal) && path.EndsWith(".bak", StringComparison.Ordinal)) return true;
        if (parts[0] is "config.toml" or "AGENTS.md" or "mcp.json" or "scene-trust.json" or "projects" or "spaces"
            or "labels" or "scenes" or "color-schemes" or "agents" or "machines" or "prompts" or "skills"
            or "rules" or "scripts" or "snippets" or "memory" or "artifacts") return true;
        if (parts is ["external-plugins", "state.json"]) return true;
        if (parts is ["dev", ..]) parts = parts[1..];
        if (parts is ["cli", ..]) parts = parts[1..];
        return parts switch
        {
            [] => true,
            [".locks", ..] => true,
            ["plugin-data", ..] => PluginState(parts),
            ["desktop"] or ["desktop", "logs", ..] or ["desktop", "preferences.json" or "appearance.json" or "windows.json" or ".codealta-folder"] => true,
            ["ui-state.yaml" or "automations.json" or "work_items.json" or "work_tag_proposals.json"
                or "saved_statistics_after_deleted_sessions.initialized" or ".codealta-folder"] => true,
            ["data"] or ["data", "alta.sqlite3" or "search.sqlite3" or "backups" or ".codealta-folder", ..] => true,
            ["sessions", "traces", ..] or ["fleet", "moves", "bundles", ..]
                or ["scratchpad", "scripts" or "codemode" or "sandbox", ..] => false,
            ["sessions" or "saved_statistics_after_deleted_sessions" or "saved_prompts" or "scratchpad"
                or "reviews" or "browser-tabs" or "codemode", ..] => true,
            ["threads", "internal", ..] or ["logs" or "tool-packages", ..] or ["browser", "managed-profiles", ..] => true,
            ["fleet"] or ["fleet", ".codealta-folder" or "moves" or "agents" or "budgets.json" or "desktop-moves.json" or "assigned-automations.json" or "assigned-automations.toml"
                or "placed-automations.json" or "automation-version-numbers.json" or "pending-automation-removals.json" or "pooled-automations.json"
                or "automation-claims.json" or "automation-policy.json" or "session-defaults.json" or "session-worktrees.json"
                or "session-principals.json" or "fleet-work-sessions.json" or "retry-receipts.json" or "held-sends.json"
                or "scope-providers.json" or "people.json" or "labels.json" or "limits.json" or "update-campaign.json", ..] => true,
            _ => false,
        };
    }

    private sealed class Session : IProfileStorageSession
    {
        private readonly Stack<IDisposable> _owned = new();
        internal void Own(IDisposable item) => _owned.Push(item);
        public IProfileDocuments Documents { get; set; } = null!;
        public void Dispose()
        {
            while (_owned.TryPop(out var item)) item.Dispose();
        }
    }
}
