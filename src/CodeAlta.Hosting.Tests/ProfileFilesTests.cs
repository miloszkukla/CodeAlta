using CodeAlta.Storage;
using Microsoft.Data.Sqlite;

namespace CodeAlta.Hosting.Tests;

[TestClass]
public sealed class ProfileFilesTests
{
    private readonly string _root = Directory.CreateTempSubdirectory("alta-storage-").FullName;

    [TestCleanup]
    public void CleanUp() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    public void Profile_OnlyStoresDurableOwnedFilesAndRestoresTheSameNames()
    {
        string[] stored =
        [
            "config.toml", "AGENTS.md", "projects/demo.md", "artifacts/demo/index.html", "memory/user/notes.md",
            "plugin-data/demo/settings.json", "sessions/2026/01/01/a.jsonl", "sessions/2026/01/01/a.attachments/img.png",
            "dev/sessions/leases/a.moved", "sessions/markers/a.json", "dev/data/alta.sqlite3", "data/backups/alta-1.sqlite3",
            "saved_statistics_after_deleted_sessions/archives.sqlite3", "saved_statistics_after_deleted_sessions.initialized",
            "cli/saved_prompts/first.md", "dev/cli/sessions/2026/01/01/b.jsonl", "dev/ui-state.yaml", "fleet/moves/a.json",
        ];
        if (!OperatingSystem.IsWindows()) stored = [.. stored, "saved_prompts/saved_prompt___draft__:global.md"];
        string[] local =
        [
            "auth/openai/token.json", "secrets/master-key", "artifacts/origin.key", "fleet/device-key.json", "mcp_token.txt",
            "plugin-data/acp/agent/account.json", "plugin-data/codex-cli/user/auth.json", "sessions/leases/a.lease",
            "sessions/traces/a.trace", "dev/alta.lock", "cache/tools/app", "worktrees/project/readme.md", "logs/application.log",
            "webview/cookies", "data/search.sqlite3", "data/alta.sqlite3-wal", "dev/data/alta.sqlite3-shm", "projects/demo.md.1.tmp",
            "external-plugins/packages/demo/plugin.cs", "altaserver.sqlite3", ".codealta-storage/snapshot",
            "plugin-data/test/secrets/token", "plugins/checkout/.git/config", "plugins/checkout/plugin.cs",
        ];
        var files = new ProfileFiles(_root, server: false);
        foreach (var path in stored.Concat(local)) Write(path);

        CollectionAssert.AreEquivalent(stored, files.Enumerate().Select(files.GetRelativePath).ToArray());
        foreach (var path in stored) Assert.AreEqual(Path.GetFullPath(path, _root), files.GetLocalPath(path));
        foreach (var path in local) Assert.ThrowsExactly<InvalidDataException>(() => files.GetLocalPath(path), path);
        Assert.IsTrue(files.IsDatabase("dev/data/alta.sqlite3"));
        Assert.IsTrue(files.IsDatabase("saved_statistics_after_deleted_sessions/archives.sqlite3"));
        Assert.IsFalse(files.IsDatabase("data/backups/alta-1.sqlite3"));
    }

    [TestMethod]
    public void Project_OnlyStoresProjectMetadata()
    {
        var files = new ProfileFiles(_root, server: false, project: true);
        string[] stored = ["tasks/task.md", "plans/plan.md", "local/issues.toml", "tags.yaml", "config.toml", "rules/user.md",
            "plugin-data/test/state.json", "prompts/project.md", "projects.toml", "scenes/canvas.json", "scripts/run.js"];
        foreach (var name in stored.Concat(["worktrees/project/source.cs", "src/code.cs", ".git/config", "data/alta.sqlite3", "local/private.txt"])) Write(name);

        CollectionAssert.AreEquivalent(stored, files.Enumerate().Select(files.GetRelativePath).ToArray());
    }

    [TestMethod]
    public void Server_ExcludesKeysSetupCodeAndProcessState()
    {
        var files = new ProfileFiles(_root, server: true);
        string[] stored = ["altaserver.sqlite3", "backups/before-update.sqlite3", "update.json"];
        foreach (var name in stored.Concat(["keys/key.xml", "setup-code.json", "tls/own-certificate.sealed",
            "altaserver.state.json", "altaserver.sqlite3-wal", "altaserver.stop", "config.toml"])) Write(name);

        CollectionAssert.AreEquivalent(stored, files.Enumerate().Select(files.GetRelativePath).ToArray());
        Assert.IsTrue(files.IsDatabase("altaserver.sqlite3"));
    }

    [TestMethod]
    public void Restore_RejectsTraversalAndNonportableNames()
    {
        var files = new ProfileFiles(_root, server: false);
        string[] invalid = ["", "/projects/a", "../projects/a", "projects/../../config.toml", "projects/a/../b", @"projects\..\config.toml",
            @"C:\projects\a", "projects/a:b", "projects/COM1.txt", "projects/a. ", "projects//b", "projects/a\0b"];
        foreach (var path in invalid) Assert.ThrowsExactly<InvalidDataException>(() => files.GetLocalPath(path), path);
    }

    [TestMethod]
    public void InventoryAndRestore_RejectLinksIncludingAncestors()
    {
        TestLinks.RequireSymbolicLinks();
        var files = new ProfileFiles(_root, server: false);
        Write("auth/secret");
        Directory.CreateSymbolicLink(Path.Combine(_root, "projects"), Path.Combine(_root, "auth"));
        File.CreateSymbolicLink(Path.Combine(_root, "config.toml"), Path.Combine(_root, "auth", "secret"));

        Assert.IsEmpty(files.Enumerate());
        Assert.ThrowsExactly<InvalidDataException>(() => files.GetLocalPath("projects/missing/new.md"));
        Assert.ThrowsExactly<InvalidDataException>(() => files.GetLocalPath("config.toml"));
        var path = Path.Combine(_root, "altaserver.sqlite3");
        File.CreateSymbolicLink(path + "-wal", Path.Combine(_root, "auth", "secret"));
        Assert.ThrowsExactly<InvalidDataException>(() => ProfileFiles.SnapshotDatabase(new FileInfo(path), Path.Combine(_root, "copy")));
        var nested = new ProfileFiles(Path.Combine(_root, "projects", "missing"), server: false);
        Assert.ThrowsExactly<InvalidDataException>(() => nested.GetLocalPath("config.toml"));
    }

    [TestMethod]
    public void DatabaseSnapshot_ContainsCommittedWalDataAndExcludesUncommittedWrites()
    {
        var path = Path.Combine(_root, "altaserver.sqlite3");
        var snapshot = Path.Combine(_root, "snapshot");
        using var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        source.Open();
        using var write = source.CreateCommand();
        write.CommandText = "PRAGMA journal_mode=WAL; CREATE TABLE items(value INTEGER); INSERT INTO items VALUES (10); BEGIN; INSERT INTO items VALUES (20);";
        write.ExecuteNonQuery();
        Assert.IsTrue(File.Exists(path + "-wal"));

        ProfileFiles.SnapshotDatabase(new FileInfo(path), snapshot);

        using var copy = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = snapshot, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        copy.Open();
        using var read = copy.CreateCommand();
        read.CommandText = "SELECT SUM(value) FROM items";
        Assert.AreEqual(10L, (long)read.ExecuteScalar()!);
    }

    private void Write(string name)
    {
        var path = Path.GetFullPath(name, _root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "example");
    }
}
