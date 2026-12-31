using System.Text;
using System.Text.Json;
using CodeAlta.Catalog;
using CodeAlta.Core.IO;
using CodeAlta.Core.Storage;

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
    public void SettingsAreVisibleToAnOpenPeerWithoutFlushingOrConsultingTheDisk()
    {
        using var profile = new TestProfile();
        var left = Path.Combine(profile.Left, "config.toml");
        var right = Path.Combine(profile.Right, "config.toml");
        File.WriteAllText(left, "local = true");
        using var first = profile.Open(profile.Left);
        using var second = profile.Open(profile.Right);

        Assert.IsNull(SafeFile.ReadAllText(left));
        SafeFile.WriteAllText(left, "temperature = 1");
        Assert.AreEqual("temperature = 1", SafeFile.ReadAllText(right));
        SafeFile.WriteAllText(right, "temperature = 2");
        Assert.AreEqual("temperature = 2", SafeFile.ReadAllText(left));
        ProfileFile.Delete(left);
        Assert.IsNull(SafeFile.ReadAllText(right));
        Assert.AreEqual("local = true", File.ReadAllText(left));
        Assert.IsEmpty(Directory.GetFileSystemEntries(profile.Right));
    }

    [TestMethod]
    public async Task ReplacingBinaryWithJsonRemovesTheAttachmentAndPersistsQueryableData()
    {
        using var profile = new TestProfile();
        using var first = profile.Open(profile.Left);
        var path = Path.Combine(profile.Left, "automations.json");
        using var http = new HttpClient();
        var documents = first.Documents!;
        var binary = documents.Commit([new(path, [0, 1, 2], "")])[0];
        var url = profile.DocumentUrl("automations.json");
        using var before = JsonDocument.Parse(await http.GetByteArrayAsync(url));
        Assert.AreEqual("content", before.RootElement.GetProperty("Results")[0].GetProperty("@metadata")
            .GetProperty("@attachments")[0].GetProperty("Name").GetString());

        var replacement = """{"Enabled":true}"""u8.ToArray();
        var version = documents.Commit([new(path, replacement, binary)])[0];
        using var after = JsonDocument.Parse(await http.GetByteArrayAsync(url));
        var stored = after.RootElement.GetProperty("Results")[0];
        Assert.IsTrue(stored.GetProperty("Data").GetProperty("Enabled").GetBoolean());
        Assert.IsFalse(stored.GetProperty("@metadata").TryGetProperty("@attachments", out _));
        Assert.AreEqual(version, documents.Stat(path)!.Version);
        CollectionAssert.AreEqual(replacement, documents.Get(path)!.Content);
        Assert.IsFalse(File.Exists(path));
    }

    [TestMethod]
    public void ScopeRespectsMachineSecretsAndNamesWithinManagedAttachments()
    {
        using var profile = new TestProfile();
        using var first = profile.Open(profile.Left);
        foreach (var name in new[] { "artifacts/origin.key", "plugin-data/builtin_artifact-drives/google.json",
            "plugin-data/builtin_pseudonymizer/key", "plugin-data/builtin_mobile/mobile-access.json",
            "fleet/telemetry.json", "fleet/update.json", "sessions/leases/example.lease" })
            Assert.IsFalse(ProfileFile.IsRemote(Path.Combine(profile.Left, name)), name);
        var path = Path.Combine(profile.Left, "sessions", "example.attachments", "Résumé #1.lock");
        ProfileFile.WriteAllText(path, "abc");
        Assert.AreEqual("abc", ProfileFile.ReadAllText(path));
        Assert.IsFalse(File.Exists(path));
        Assert.IsTrue(ProfileFile.IsRemote(Path.Combine(profile.Left, "dev", "cli", "data", "alta.sqlite3")));
    }

    [TestMethod]
    public void SupplementaryCharactersRoundTripInNamesAndTextWithoutDecodingLiteralEscapes()
    {
        using var profile = new TestProfile();
        using var first = profile.Open(profile.Left);
        using var second = profile.Open(profile.Right);
        const string name = "a🤷𐐷.txt";
        const string text = @"🤷🏽 人 🎉 𐐷 \🤷 \\🤷 \uD83E\uDD37";
        ProfileFile.WriteAllText(Path.Combine(profile.Left, "prompts", name), text);
        var path = ProfileDirectory.GetFiles(Path.Combine(profile.Right, "prompts")).Single();
        Assert.AreEqual(name, Path.GetFileName(path));
        Assert.AreEqual(text, ProfileFile.ReadAllText(path));
    }

    [TestMethod]
    public void ConflictsRollBackTheEntireBatchIncludingAttachments()
    {
        using var profile = new TestProfile();
        using var first = profile.Open(profile.Left);
        using var second = profile.Open(profile.Right);
        var journal = Path.Combine(profile.Left, "sessions", "a.jsonl");
        var image = Path.Combine(profile.Left, "sessions", "a.attachments", "image.bin");
        var peerImage = Path.Combine(profile.Right, "sessions", "a.attachments", "image.bin");
        var bytes = new byte[1024 * 1024 + 17];
        new Random(42).NextBytes(bytes);
        var database = ProfileDocuments.For(image)!;
        var versions = database.Commit([new(journal, "one\n"u8.ToArray(), ""), new(image, bytes, "")]);
        CollectionAssert.AreEqual(bytes, ProfileFile.ReadAllBytes(peerImage));
        Assert.AreEqual(versions[1], ProfileFile.Stat(peerImage)!.Version);

        ProfileFile.WriteAllBytes(peerImage, [0, 1, 2]);
        Assert.ThrowsExactly<ProfileConflictException>(() =>
            database.Commit([new(journal, "two\n"u8.ToArray(), versions[0]), new(image, null, versions[1])]));
        Assert.AreEqual("one\n", ProfileFile.ReadAllText(journal));
        CollectionAssert.AreEqual(new byte[] { 0, 1, 2 }, ProfileFile.ReadAllBytes(image));

        using var old = ProfileFile.Open(journal, FileMode.Append, FileAccess.Write);
        old.Write("stale\n"u8);
        ProfileFile.AppendAllText(Path.Combine(profile.Right, "sessions", "a.jsonl"), "winner\n");
        Assert.ThrowsExactly<ProfileConflictException>(old.Flush);
        Assert.AreEqual("one\nwinner\n", ProfileFile.ReadAllText(journal));
        Assert.IsFalse(Directory.Exists(Path.Combine(profile.Left, "sessions")));
    }

    [TestMethod]
    public async Task ProjectCatalogAndJournalUseLiveDocumentsAcrossRoots()
    {
        using var profile = new TestProfile();
        using var first = profile.Open(profile.Left);
        using var second = profile.Open(profile.Right);
        var left = new CatalogOptions { GlobalRoot = profile.Left };
        var right = new CatalogOptions { GlobalRoot = profile.Right };
        var writer = new ProjectCatalog(left);
        var reader = new ProjectCatalog(right);
        var project = await writer.UpsertFromPathAsync(profile.Project);
        Assert.AreEqual(project.Id, (await reader.LoadAsync()).Single().Id);
        Assert.IsTrue(await writer.DeleteAsync(project));
        Assert.IsEmpty(await reader.LoadAsync());
        Assert.IsFalse(Directory.Exists(left.ProjectsRoot));

        var now = DateTimeOffset.UtcNow;
        var session = new SessionViewDescriptor
        {
            SessionId = "example", Kind = SessionViewKind.GlobalSession, ProviderId = "openai", ProviderKey = "openai",
            WorkingDirectory = profile.Project, Title = "Direct", CreatedAt = now, UpdatedAt = now,
        };
        var journals = new SessionViewJournalStore(left);
        await journals.EnsureHeaderAsync(session);
        var other = new SessionViewJournalStore(right);
        Assert.IsNotNull(await other.ReadHeaderAsync(session.SessionId, now));
        Assert.IsFalse(Directory.Exists(left.SessionsRoot));
        Assert.IsFalse(File.Exists(left.ApplicationDatabasePath));
        Assert.IsFalse(File.Exists(right.ApplicationDatabasePath));
    }

    [TestMethod]
    public async Task PluginTransactionsCommitStructuredRowsAndNeverOpenADatabaseFile()
    {
        using var profile = new TestProfile();
        using var first = profile.Open(profile.Left);
        using var second = profile.Open(profile.Right);
        await using var a = ApplicationDatabase.Create(new CatalogOptions { GlobalRoot = profile.Left });
        await using var b = ApplicationDatabase.Create(new CatalogOptions { GlobalRoot = profile.Right });
        await a.WriteAsync("test", async (connection, token) =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE example (name TEXT); INSERT INTO example VALUES ('Raven');";
            await command.ExecuteNonQueryAsync(token);
        });
        var rows = Path.Combine(b.DatabasePath, "rows", "t_example") + Path.DirectorySeparatorChar;
        var row = ProfileDocuments.For(b.DatabasePath)!.List(rows).Single();
        using var json = JsonDocument.Parse(row.Content);
        Assert.AreEqual("Raven", json.RootElement.GetProperty("Columns").GetProperty("name").GetString());
        await b.WriteAsync("test", async (connection, token) =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE example SET name = 'Changed 🤷𐐷';";
            await command.ExecuteNonQueryAsync(token);
        });
        Assert.AreEqual("Changed 🤷𐐷", await a.ReadAsync("test", async (connection, token) =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT name FROM example;";
            return (string)(await command.ExecuteScalarAsync(token))!;
        }));
        Assert.IsFalse(File.Exists(a.DatabasePath));
        Assert.IsFalse(File.Exists(b.DatabasePath));
    }

    [TestMethod]
    public void PrefixesArePagedAndOnlySelectedProjectMetadataIsRemote()
    {
        using var profile = new TestProfile();
        using var storage = profile.Open(profile.Left, includeProject: true);
        var root = Path.Combine(profile.Project, ".alta", "tasks");
        var documents = ProfileDocuments.For(root)!;
        documents.Commit(Enumerable.Range(0, 150).Select(i => new ProfileChange(Path.Combine(root, $"{i}.md"), Encoding.UTF8.GetBytes($"Task {i}"))).ToArray());
        Assert.HasCount(150, ProfileDirectory.GetFiles(root, "*.md"));
        ProfileFile.Move(Path.Combine(root, "1.md"), Path.Combine(root, "moved.md"));
        Assert.AreEqual("Task 1", ProfileFile.ReadAllText(Path.Combine(root, "moved.md")));
        Assert.IsFalse(Directory.Exists(root));
        Assert.IsFalse(ProfileFile.IsRemote(Path.Combine(profile.Project, "code.cs")));
        Assert.IsFalse(ProfileFile.IsRemote(Path.Combine(profile.Left, "auth", "token.json")));
        Assert.IsFalse(ProfileFile.IsRemote(Path.Combine(profile.Left, "secrets", "key")));
        Assert.ThrowsExactly<InvalidDataException>(() => documents.Get(Path.Combine(root, "..", "..", "code.cs")));
    }

    // Only run against a disposable local database. No destructive cleanup of an existing database.
    private sealed class TestProfile : IDisposable
    {
        private readonly Dictionary<string, string> _environment;
        private readonly DirectoryInfo _directory;

        internal TestProfile()
        {
            var url = Environment.GetEnvironmentVariable("CODEALTA_TEST_RAVENDB_URL");
            var database = Environment.GetEnvironmentVariable("CODEALTA_TEST_RAVENDB_DATABASE");
            if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(database))
                Assert.Inconclusive("Set CODEALTA_TEST_RAVENDB_URL and CODEALTA_TEST_RAVENDB_DATABASE for a local RavenDB test database.");
            var uri = new Uri(url, UriKind.Absolute);
            Assert.IsTrue(uri.IsLoopback && uri.Scheme is "http" or "https");
            _environment = new()
            {
                ["CODEALTA_STORAGE"] = "RavenDB",
                ["CODEALTA_RAVENDB_URL"] = url,
                ["CODEALTA_RAVENDB_DATABASE"] = database,
                ["CODEALTA_RAVENDB_PROFILE"] = Guid.NewGuid().ToString("N"),
            };
            _directory = Directory.CreateTempSubdirectory("CodeAlta-RavenDB-");
            Left = _directory.CreateSubdirectory("left").FullName;
            Right = _directory.CreateSubdirectory("right").FullName;
            Project = _directory.CreateSubdirectory("project").FullName;
        }

        public string Left { get; }
        public string Right { get; }
        public string Project { get; }

        public string DocumentUrl(string path)
            => _environment["CODEALTA_RAVENDB_URL"]!.TrimEnd('/') + "/databases/" + _environment["CODEALTA_RAVENDB_DATABASE"]
                + "/docs?id=codealta/profile/" + _environment["CODEALTA_RAVENDB_PROFILE"] + "/" + path;

        public IProfileStorageSession Open(string root, bool includeProject = false) => ProfileStorage.Open(root, key =>
            key == "CODEALTA_RAVENDB_PROJECTS" && includeProject ? Project : _environment.GetValueOrDefault(key));
        public void Dispose() => _directory.Delete(recursive: true);
    }
}
