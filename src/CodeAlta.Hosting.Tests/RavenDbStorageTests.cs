using CodeAlta.Core.Storage;
using Microsoft.Data.Sqlite;

namespace CodeAlta.Hosting.Tests;

[TestClass]
public sealed class RavenDbStorageTests
{
    [TestMethod]
    public void InvalidConfigurationFailsBeforeTouchingTheProfileWithoutDisclosingSecrets()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        foreach (var url in new[] { null, "http://example.org", "https://private:password@example.org", "https://example.org/?token=private" })
        {
            var failure = Assert.ThrowsExactly<IOException>(() => ProfileStorage.Open(path, name => name switch
            {
                "CODEALTA_STORAGE" => "RavenDB",
                "CODEALTA_RAVENDB_URL" => url,
                _ => null,
            }));
            StringAssert.Contains(failure.Message, "CODEALTA_RAVENDB_URL");
            Assert.IsFalse(failure.Message.Contains("private", StringComparison.Ordinal));
            Assert.IsFalse(Directory.Exists(path));
        }
    }

    [TestMethod]
    public void SeedAndRestoreKeepJournalsAttachmentsAndDeveloperStateSeparateFromLocalFiles()
    {
        using var profile = new TestProfile();
        var source = profile.NewRoot();
        const string journal = "sessions/2026/01/02/test.jsonl";
        const string attachment = "sessions/2026/01/02/test.attachments/image.bin";
        var bytes = new byte[1024 * 1024 + 17];
        new Random(42).NextBytes(bytes);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(source, attachment))!);
        File.WriteAllBytes(Path.Combine(source, attachment), bytes);
        File.WriteAllText(Path.Combine(source, journal), "{\"event\":1}\n");
        var timestamp = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(Path.Combine(source, journal), timestamp);
        Directory.CreateDirectory(Path.Combine(source, "dev"));
        File.WriteAllText(Path.Combine(source, "dev/ui-state.yaml"), "mode: dev");
        File.WriteAllText(Path.Combine(source, "ui-state.yaml"), "mode: normal");
        File.WriteAllText(Path.Combine(source, "alta.lock"), "local lock");
        File.WriteAllText(Path.Combine(source, "dev/mcp_url.txt"), "local endpoint");
        Directory.CreateDirectory(Path.Combine(source, "auth"));
        File.WriteAllText(Path.Combine(source, "auth/token.json"), "synthetic");

        using (var storage = profile.Open(source))
            storage.Flush();

        var copy = profile.NewRoot();
        using var restored = profile.Open(copy);
        Assert.AreEqual("{\"event\":1}\n", File.ReadAllText(Path.Combine(copy, journal)));
        Assert.AreEqual(timestamp, File.GetLastWriteTimeUtc(Path.Combine(copy, journal)));
        CollectionAssert.AreEqual(bytes, File.ReadAllBytes(Path.Combine(copy, attachment)));
        Assert.AreEqual("mode: dev", File.ReadAllText(Path.Combine(copy, "dev/ui-state.yaml")));
        Assert.AreEqual("mode: normal", File.ReadAllText(Path.Combine(copy, "ui-state.yaml")));
        Assert.IsFalse(File.Exists(Path.Combine(copy, "alta.lock")));
        Assert.IsFalse(File.Exists(Path.Combine(copy, "dev/mcp_url.txt")));
        Assert.IsFalse(File.Exists(Path.Combine(copy, "auth/token.json")));
    }

    [TestMethod]
    public void FlushPublishesLiveChangesAndDisposePublishesLaterEditsAndDeletion()
    {
        using var profile = new TestProfile();
        var source = profile.NewRoot();
        using (var storage = profile.Open(source))
        {
            File.WriteAllText(Path.Combine(source, "config.toml"), "version = 1");
            File.WriteAllText(Path.Combine(source, "ui-state.yaml"), "old");
            storage.Flush();
            var first = profile.NewRoot();
            using (profile.Open(first))
            {
                Assert.AreEqual("version = 1", File.ReadAllText(Path.Combine(first, "config.toml")));
                Assert.AreEqual("old", File.ReadAllText(Path.Combine(first, "ui-state.yaml")));
            }

            File.WriteAllText(Path.Combine(source, "config.toml"), "version = 2");
            File.Delete(Path.Combine(source, "ui-state.yaml"));
        }

        var last = profile.NewRoot();
        using var restored = profile.Open(last);
        Assert.AreEqual("version = 2", File.ReadAllText(Path.Combine(last, "config.toml")));
        Assert.IsFalse(File.Exists(Path.Combine(last, "ui-state.yaml")));
    }

    [TestMethod]
    public void FlushIncludesCommittedRowsStillInTheWriteAheadLog()
    {
        using var profile = new TestProfile();
        var source = profile.NewRoot();
        using var storage = profile.Open(source);
        Directory.CreateDirectory(Path.Combine(source, "data"));
        const string database = "data/alta.sqlite3";
        using var writer = new SqliteConnection($"Data Source={Path.Combine(source, database)};Pooling=False");
        writer.Open();
        using var write = writer.CreateCommand();
        write.CommandText = "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; CREATE TABLE example (n INTEGER); INSERT INTO example VALUES (42);";
        write.ExecuteNonQuery();
        Assert.IsGreaterThan(0L, new FileInfo(Path.Combine(source, database + "-wal")).Length);
        storage.Flush();

        var copy = profile.NewRoot();
        using var restored = profile.Open(copy);
        Assert.IsTrue(File.Exists(Path.Combine(copy, database + ".restored")));
        using var reader = new SqliteConnection($"Data Source={Path.Combine(copy, database)};Pooling=False;Mode=ReadOnly");
        reader.Open();
        using var read = reader.CreateCommand();
        read.CommandText = "SELECT n FROM example";
        Assert.AreEqual(42L, (long)read.ExecuteScalar()!);
    }

    [TestMethod]
    public void StaleWriterAndConflictingLocalSeedCannotOverwriteTheProfile()
    {
        using var profile = new TestProfile();
        var source = profile.NewRoot();
        File.WriteAllText(Path.Combine(source, "config.toml"), "version = 1");
        using var current = profile.Open(source);
        current.Flush();
        var other = profile.NewRoot();
        var stale = profile.Open(other);
        File.WriteAllText(Path.Combine(source, "config.toml"), "version = 2");
        current.Flush();
        File.WriteAllText(Path.Combine(other, "config.toml"), "version = 3");
        Assert.Throws<IOException>(stale.Dispose);
        Assert.AreEqual("version = 3", File.ReadAllText(Path.Combine(other, "config.toml")));

        var conflict = profile.NewRoot();
        File.WriteAllText(Path.Combine(conflict, "config.toml"), "version = 4");
        Assert.Throws<IOException>(() => profile.Open(conflict));
        Assert.AreEqual("version = 4", File.ReadAllText(Path.Combine(conflict, "config.toml")));
        var copy = profile.NewRoot();
        using var restored = profile.Open(copy);
        Assert.AreEqual("version = 2", File.ReadAllText(Path.Combine(copy, "config.toml")));
    }

    [TestMethod]
    public void TwoHostsShareTheWorkingCopyAndDetectAnEditWithAnUnchangedFileStamp()
    {
        using var profile = new TestProfile();
        var root = profile.NewRoot();
        var settings = Path.Combine(root, "config.toml");
        File.WriteAllText(settings, "version = 1");
        var stamp = File.GetLastWriteTimeUtc(settings);
        using (var desktop = profile.Open(root))
        {
            using (profile.Open(root))
            {
                File.WriteAllText(settings, "version = 2");
                File.SetLastWriteTimeUtc(settings, stamp);
            }
            File.WriteAllText(Path.Combine(root, "mcp.json"), "{}");
            desktop.Flush();
        }
        File.Delete(settings);
        File.Delete(Path.Combine(root, "mcp.json"));
        using var reopened = profile.Open(root);
        Assert.AreEqual("version = 2", File.ReadAllText(settings));
        Assert.AreEqual("{}", File.ReadAllText(Path.Combine(root, "mcp.json")));
    }

    [TestMethod]
    public void RepeatedBlocksSurviveRemovalOfAnotherFileThatReferencesThem()
    {
        using var profile = new TestProfile();
        var root = profile.NewRoot();
        var folder = Directory.CreateDirectory(Path.Combine(root, "artifacts")).FullName;
        var content = new byte[2 * 1024 * 1024];
        using (var storage = profile.Open(root))
        {
            File.WriteAllBytes(Path.Combine(folder, "file.bin"), content);
            File.WriteAllBytes(Path.Combine(folder, "copy.bin"), content);
            storage.Flush();
            File.Delete(Path.Combine(folder, "file.bin"));
        }
        var copy = profile.NewRoot();
        using var restored = profile.Open(copy);
        CollectionAssert.AreEqual(content, File.ReadAllBytes(Path.Combine(copy, "artifacts/copy.bin")));
        Assert.IsFalse(File.Exists(Path.Combine(copy, "artifacts/file.bin")));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void MissingProjectDirectoryCannotPublishDeletions(bool checkoutStillExists)
    {
        using var profile = new TestProfile();
        var root = profile.NewRoot();
        var project = profile.NewRoot();
        profile.Projects = project;
        var folder = Directory.CreateDirectory(Path.Combine(project, ".alta")).FullName;
        var settings = Path.Combine(folder, "config.toml");
        File.WriteAllText(settings, "version = 1");
        var storage = profile.Open(root);

        Directory.Move(project, project + "-moved");
        if (checkoutStillExists) Directory.CreateDirectory(project);
        Assert.Throws<IOException>(storage.Dispose);

        Directory.CreateDirectory(project);
        using var restored = profile.Open(root);
        Assert.AreEqual("version = 1", File.ReadAllText(settings));
    }

    [TestMethod]
    public void FailedRestoreCannotAuthorizeAPartialWorkingCopy()
    {
        using var profile = new TestProfile();
        var root = profile.NewRoot();
        var settings = Path.Combine(root, "config.toml");
        var mcp = Path.Combine(root, "mcp.json");
        File.WriteAllText(settings, "version = 1");
        File.WriteAllText(mcp, "{}");
        using (profile.Open(root)) { }

        File.Delete(settings);
        File.Delete(mcp);
        Directory.CreateDirectory(mcp);
        Assert.Throws<IOException>(() => profile.Open(root));
        Directory.Delete(mcp);
        // After the interruption only some of the original files are present.
        File.WriteAllText(settings, "version = 1");
        Assert.Throws<IOException>(() => { using var incomplete = profile.Open(root); });

        var copy = profile.NewRoot();
        using var restored = profile.Open(copy);
        Assert.AreEqual("{}", File.ReadAllText(Path.Combine(copy, "mcp.json")));
    }

    [TestMethod]
    public void ProjectStorageRequiresExplicitSelectionAndNeverTouchesTheSourceTree()
    {
        using var profile = new TestProfile();
        var project = profile.NewRoot();
        var task = Path.Combine(project, ".alta/tasks/work.md");
        Directory.CreateDirectory(Path.GetDirectoryName(task)!);
        File.WriteAllText(task, "Task");
        var source = Path.Combine(project, "code.cs");
        File.WriteAllText(source, "source");
        var root = profile.NewRoot();
        profile.Projects = project;
        using (profile.Open(root)) { }
        File.Delete(task);
        File.Delete(source);
        profile.Projects = null;
        using (profile.Open(root)) Assert.IsFalse(File.Exists(task));
        profile.Projects = project;
        using var reopened = profile.Open(root);
        Assert.AreEqual("Task", File.ReadAllText(task));
        Assert.IsFalse(File.Exists(source));
        Assert.IsFalse(Directory.Exists(Path.Combine(project, ".alta/.codealta-storage")));
    }

    // Use a disposable database. Each test leaves its own synthetic profile there.
    private sealed class TestProfile : IDisposable
    {
        private readonly Dictionary<string, string> _environment;
        private readonly DirectoryInfo _directory;

        public TestProfile()
        {
            var url = Environment.GetEnvironmentVariable("CODEALTA_TEST_RAVENDB_URL");
            var database = Environment.GetEnvironmentVariable("CODEALTA_TEST_RAVENDB_DATABASE");
            if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(database))
                Assert.Inconclusive("Set CODEALTA_TEST_RAVENDB_URL and CODEALTA_TEST_RAVENDB_DATABASE for a local RavenDB test database.");

            var uri = new Uri(url, UriKind.Absolute);
            Assert.IsTrue(uri.IsLoopback && uri.Scheme is "http" or "https", "Only loopback RavenDB servers are allowed.");
            _environment = new()
            {
                ["CODEALTA_STORAGE"] = "RavenDB",
                ["CODEALTA_RAVENDB_URL"] = url,
                ["CODEALTA_RAVENDB_DATABASE"] = database,
                ["CODEALTA_RAVENDB_PROFILE"] = Guid.NewGuid().ToString("N"),
            };
            _directory = Directory.CreateTempSubdirectory("CodeAlta-RavenDB-");
        }

        internal string? Projects { get; set; }
        public string NewRoot() => _directory.CreateSubdirectory(Guid.NewGuid().ToString("N")).FullName;
        public IProfileStorageSession Open(string root) => ProfileStorage.Open(root, key =>
            key == "CODEALTA_RAVENDB_PROJECTS" ? Projects : _environment.GetValueOrDefault(key));
        public void Dispose() => _directory.Delete(recursive: true);
    }
}
