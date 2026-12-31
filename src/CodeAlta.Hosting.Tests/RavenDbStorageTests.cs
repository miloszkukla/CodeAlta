using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Secrets;
using CodeAlta.Core.IO;
using CodeAlta.Core.Storage;
using CodeAlta.NativeEngines;
using CodeAlta.Plugins;
using CodeAlta.Plugins.Abstractions;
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
            "fleet/moves/bundles/id/repo.patch", "browser/downloads/item", "scratchpad/scripts/run.js", "fleet/telemetry.json", "fleet/update.json", "sessions/leases/example.lease" })
            Assert.IsFalse(ProfileFile.IsRemote(Path.Combine(profile.Left, name)), name);
        var path = Path.Combine(profile.Left, "sessions", "example.attachments", "Résumé #1.lock");
        ProfileFile.WriteAllText(path, "abc");
        Assert.AreEqual("abc", ProfileFile.ReadAllText(path));
        Assert.IsFalse(File.Exists(path));
        Assert.IsTrue(ProfileFile.IsRemote(Path.Combine(profile.Left, "dev", "cli", "data", "alta.sqlite3")));
    }

    [TestMethod]
    public async Task ProtectedDocuments_RequireTheSameKeyAcrossRootsAndNeverSendPlaintext()
    {
        using var profile = new TestProfile();
        var keyFile = Path.Combine(profile.Project, "key");
        File.WriteAllBytes(keyFile, RandomNumberGenerator.GetBytes(32));
        const string relative = "auth/copilot/credential.json";
        var credentials = """{"secret":"never-persist-clear"}"""u8.ToArray();
        var key = RandomNumberGenerator.GetBytes(32);
        using (var first = profile.Open(profile.Left, keyFile: keyFile))
        using (var second = profile.Open(profile.Right, keyFile: keyFile))
        {
            foreach (var name in new[] { "secrets/master.key", "artifacts/origin.key", "auth/mcp/example.json",
                "auth/openai-codex-subscription/test.credential", "fleet/device-key.json", "fleet/environment-admissions.json",
                "plugin-data/builtin_mobile/mobile-access.json", "dev/plugin-data/builtin_pseudonymizer/sessions/test.json" })
                Assert.IsTrue(ProfileFile.IsRemote(Path.Combine(profile.Left, name)), name);
            Assert.Contains(keyFile, ProfileDocuments.NativeFor(profile.Left)!.PrivatePaths);
            var path = Path.Combine(profile.Left, relative);
            var secret = Path.Combine(profile.Left, "secrets", "master.key");
            var remote = Path.Combine(profile.Right, relative);
            var version = first.Documents!.Commit([new(path, credentials, "", Json: true), new(secret, key, "")])[0];
            var peer = second.Documents!.GetMany([remote, Path.Combine(profile.Right, "secrets", "master.key")]);
            CollectionAssert.AreEqual(credentials, peer[0]!.Content);
            CollectionAssert.AreEqual(key, peer[1]!.Content);
            CollectionAssert.AreEqual(key, second.Documents.List(Path.Combine(profile.Right, "secrets") + Path.DirectorySeparatorChar).Single().Content);
            new LocalSecretStore(profile.Left).SetSecret("TOKEN", "synthetic-token", "test");
            Assert.IsTrue(new LocalSecretStore(profile.Right).TryGetSecret("TOKEN", out var value));
            Assert.AreEqual("synthetic-token", value);
            using var http = new HttpClient();
            async Task<string> Ciphertext()
            {
                var response = await http.GetStringAsync(profile.DocumentUrl(relative));
                Assert.IsFalse(response.Contains("never-persist-clear", StringComparison.Ordinal));
                using var result = JsonDocument.Parse(response);
                var document = result.RootElement.GetProperty("Results")[0];
                Assert.IsFalse(document.TryGetProperty("Data", out _));
                Assert.IsFalse(document.TryGetProperty("Text", out _));
                return document.GetProperty("ProtectedV1").GetString()!;
            }
            var before = await Ciphertext();
            first.Documents.Commit([new(path, credentials, version, Json: true)]);
            Assert.AreNotEqual(before, await Ciphertext());
            Assert.IsEmpty(Directory.GetFileSystemEntries(profile.Left));
            Assert.IsEmpty(Directory.GetFileSystemEntries(profile.Right));
        }

        Assert.ThrowsExactly<IOException>(() => profile.Open(profile.Left));
        File.WriteAllBytes(keyFile, RandomNumberGenerator.GetBytes(32));
        Assert.ThrowsExactly<IOException>(() => profile.Open(profile.Left, keyFile: keyFile));
        File.WriteAllBytes(keyFile, [1]);
        Assert.ThrowsExactly<IOException>(() => profile.Open(profile.Left, keyFile: keyFile));
    }

    [TestMethod]
    public void ProfileWriterAndSessionOwnership_AreSharedBetweenPhysicalRoots()
    {
        using var profile = new TestProfile();
        using var first = profile.Open(profile.Left);
        using var second = profile.Open(profile.Right);
        using (var owner = ProfileLock.AcquireInstance(profile.Left))
        {
            Assert.IsNotNull(owner);
            Assert.ThrowsExactly<ProfileInUseException>(() => ProfileLock.AcquireInstance(profile.Right));
        }
        using var next = ProfileLock.AcquireInstance(profile.Right);
        Assert.IsNotNull(next);
        using (ProfileLock.Acquire(Path.Combine(profile.Left, "config.toml.lock"), TimeSpan.Zero))
            Assert.ThrowsExactly<TimeoutException>(() => ProfileLock.Acquire(Path.Combine(profile.Right, "config.toml.lock"), TimeSpan.Zero));
        var left = new SessionLeaseStore(new CatalogOptions { GlobalRoot = profile.Left });
        var right = new SessionLeaseStore(new CatalogOptions { GlobalRoot = profile.Right });
        using (var held = left.TryAcquire("example", new("desktop", "one")))
        {
            Assert.IsNotNull(held);
            Assert.AreEqual("one", right.TryReadHolder("example")?.InstanceId);
            Assert.IsNull(right.TryAcquire("example", new("node", "two")));
        }
        using var lease = right.TryAcquire("example", new("node", "two"));
        Assert.IsNotNull(lease);
        Assert.IsEmpty(Directory.GetFileSystemEntries(profile.Left));
        Assert.IsEmpty(Directory.GetFileSystemEntries(profile.Right));
    }

    [TestMethod]
    public void LogsAndManagedNames_AreSharedAndNativeDirectoriesAreSeparate()
    {
        using var profile = new TestProfile();
        using var first = profile.Open(profile.Left, nativeRoot: profile.Project);
        using var second = profile.Open(profile.Right, nativeRoot: profile.Project);
        foreach (var name in new[] { "logs/altanode.log", "desktop/logs/alta.log", "dev/cli/logs/altacli.log" })
        {
            var left = ProfileLog.For(Path.Combine(profile.Left, name))!;
            var right = ProfileLog.For(Path.Combine(profile.Right, name))!;
            left.Append("first\n");
            right.Append("second\n");
            left.Append("third\n");
            Assert.AreEqual("second\nthird\n", right.ReadTail(2, out _));
        }
        var storage = ProfileDocuments.NativeFor(profile.Left)!;
        Assert.IsTrue(ProfileFile.IsRemote(Path.Combine(storage.PackageRoot!, "v1", "part.bin")));
        Assert.IsTrue(ProfileFile.IsRemote(Path.Combine(profile.Left, "browser", "managed-profiles", "test.json")));
        var worktrees = new CatalogOptions { GlobalRoot = profile.Left }.WorktreesRoot;
        Assert.AreEqual(worktrees, new CatalogOptions { GlobalRoot = profile.Right }.WorktreesRoot);
        StringAssert.StartsWith(worktrees, profile.Project + Path.DirectorySeparatorChar);
        var browsers = storage.BrowserProfilesRoot(Path.Combine(profile.Left, "dev"));
        StringAssert.StartsWith(browsers, profile.Project + Path.DirectorySeparatorChar);
        StringAssert.EndsWith(browsers, Path.Combine("dev", "browser", "profiles"));
        Assert.IsFalse(ProfileFile.IsRemote(browsers));
        Assert.IsEmpty(Directory.GetFileSystemEntries(profile.Left));
        Assert.IsEmpty(Directory.GetFileSystemEntries(profile.Right));
    }

    [TestMethod]
    public async Task VerifiedPackage_IsAnAttachmentAndRestoresOnASecondMachineWithoutNetwork()
    {
        using var profile = new TestProfile();
        using var first = profile.Open(profile.Left);
        using var second = profile.Open(profile.Right);
        var package = RandomNumberGenerator.GetBytes(65_536);
        var digest = Convert.ToHexStringLower(SHA256.HashData(package));
        var file = new PinnedFile("runtime.zip", package.Length, digest);
        var source = new Uri("https://example.invalid/runtime.zip");
        using var downloader = new PinnedDownloader(new Offline(), null);
        // Resume an already complete download so that neither install needs an external origin.
        File.WriteAllBytes(Path.Combine(profile.Left, file.Name + ".part"), package);
        await downloader.DownloadAsync(source, file, profile.Left, new Progress(), default);
        await downloader.DownloadAsync(source, file, profile.Right, new Progress(), default);
        CollectionAssert.AreEqual(package, File.ReadAllBytes(Path.Combine(profile.Right, file.Name)));
        Assert.IsFalse(Directory.Exists(Path.Combine(profile.Right, "tool-packages")));
        using var http = new HttpClient();
        var url = profile.DocumentUrl($"tool-packages/v1/{digest}/00000000.bin");
        using var response = JsonDocument.Parse(await http.GetByteArrayAsync(url));
        var metadata = response.RootElement.GetProperty("Results")[0].GetProperty("@metadata");
        Assert.AreEqual("CodeAltaPackages", metadata.GetProperty("@collection").GetString());
        Assert.AreEqual("content", metadata.GetProperty("@attachments")[0].GetProperty("Name").GetString());
    }

    private sealed class Offline : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new AssertFailedException("A verified package should be available without contacting its origin.");
    }

    private sealed class Progress : IPinnedDownloadProgress
    {
        public void Received(long bytes) { }
        public void Checking(PinnedFile file) { }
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
        await journals.AppendStateAsync(session, new SessionViewLocalState { ProviderKey = "openai", ModelId = "first" });
        var other = new SessionViewJournalStore(right);
        Assert.AreEqual("first", (await other.ReadLatestStateAsync(session.SessionId, now))?.ModelId);
        await journals.AppendStateAsync(session, new SessionViewLocalState { ProviderKey = "openai", ModelId = "updated" });
        Assert.AreEqual("updated", (await other.ReadLatestStateAsync(session.SessionId, now))?.ModelId);
        Assert.IsNotNull(await other.ReadHeaderAsync(session.SessionId, now));
        Assert.IsFalse(Directory.Exists(left.SessionsRoot));
        Assert.IsFalse(File.Exists(left.ApplicationDatabasePath));
        Assert.IsFalse(File.Exists(right.ApplicationDatabasePath));
    }

    [TestMethod]
    public async Task NativeQueriesPageFilterAndMultiLoadAcrossOpenClientsWithoutSql()
    {
        using var profile = new TestProfile();
        using var first = profile.Open(profile.Left);
        using var second = profile.Open(profile.Right);
        await using var a = ApplicationDatabase.Create(new CatalogOptions { GlobalRoot = profile.Left });
        await using var b = ApplicationDatabase.Create(new CatalogOptions { GlobalRoot = profile.Right });
        var left = Path.Combine(a.DatabasePath, "items") + Path.DirectorySeparatorChar;
        var right = Path.Combine(b.DatabasePath, "items") + Path.DirectorySeparatorChar;
        var items = Enumerable.Range(0, 150).Select(i => new ProfileChange(left + i,
            Encoding.UTF8.GetBytes($$"""{"Name":"Hello Raven","Count":{{i}},"Body":"green wooded valley"}"""), "", Json: true)).ToArray();
        a.Documents!.Commit(items);
        var store = b.Documents!;
        var matches = store.Query(right, new ProfileFilter("Name", "Hello Raven"),
            new ProfileFilter("Count", 10L, ProfileComparison.AtLeast));
        Assert.HasCount(140, matches);
        Assert.HasCount(140, matches.Select(doc => doc.Path).Distinct().ToArray());
        Assert.IsEmpty(store.Query(right, new ProfileFilter("Name", "hello raven")));
        Assert.HasCount(150, store.Query(right, new ProfileFilter("Name", "Hello", ProfileComparison.StartsWith)));
        Assert.HasCount(150, store.Query(right, new ProfileFilter("Body", "green valley", ProfileComparison.Search)));
        Assert.IsEmpty(store.Query(right, new ProfileFilter("Body", "green orange", ProfileComparison.Search)));
        Assert.ThrowsExactly<ArgumentException>(() => store.Query(right, new ProfileFilter("Name or true", "a")));
        Assert.IsNull(store.GetMany([right + "missing"]).Single());
        var batch = store.GetMany([right + "10", right + "missing", right + "0", right + "10"]);
        Assert.AreEqual(right + "10", batch[0]!.Path);
        Assert.IsNull(batch[1]);
        Assert.AreEqual(right + "0", batch[2]!.Path);
        Assert.AreEqual(batch[0]!.Version, batch[3]!.Version);
        store.Commit([new(right + "10", null, batch[0]!.Version)]);
        Assert.IsNull(a.Documents.Get(left + "10"));
        await Assert.ThrowsExactlyAsync<NotSupportedException>(async () =>
            await a.WriteAsync("test", (_, _) => ValueTask.CompletedTask));
        Assert.IsFalse(Directory.Exists(Path.GetDirectoryName(a.DatabasePath)));
        Assert.IsFalse(Directory.Exists(Path.GetDirectoryName(b.DatabasePath)));
    }

    [TestMethod]
    public void SharedPluginDatabaseRequiresAFreshProfileAndLeavesTheOldDataIntact()
    {
        using var profile = new TestProfile();
        using var first = profile.Open(profile.Left);
        using var peer = profile.Open(profile.Right);
        var left = new CatalogOptions { GlobalRoot = profile.Left };
        var right = new CatalogOptions { GlobalRoot = profile.Right };
        var head = Path.Combine(left.ApplicationDatabasePath, "plugin-sql", "head.json");
        var bytes = """{"Revision":2,"Length":16384}"""u8.ToArray();
        var version = first.Documents!.Commit([new(head, bytes, "", Json: true)])[0];

        var error = Assert.ThrowsExactly<InvalidDataException>(() => ApplicationDatabase.Create(right));
        StringAssert.Contains(error.Message, "empty profile");
        var retained = first.Documents.Get(head)!;
        Assert.AreEqual(version, retained.Version);
        CollectionAssert.AreEqual(bytes, retained.Content);
        Assert.IsFalse(Directory.Exists(Path.GetDirectoryName(right.ApplicationDatabasePath)));
    }

    [TestMethod]
    public async Task PluginSqlCallbacksPersistAcrossPeersAndReopenWithoutRewritingUnchangedPages()
    {
        using var profile = new TestProfile();
        var payload = RandomNumberGenerator.GetBytes(128 * 1024 + 37);
        using (var first = profile.Open(profile.Left))
        using (var second = profile.Open(profile.Right))
        {
            await using var a = ApplicationDatabase.Create(new CatalogOptions { GlobalRoot = profile.Left });
            await using var b = ApplicationDatabase.Create(new CatalogOptions { GlobalRoot = profile.Right });
            var left = await OpenMetricsAsync(a);
            var right = await OpenMetricsAsync(b);
            await left.WriteAsync(async (connection, token) =>
            {
                await using var command = connection.CreateCommand();
                command.CommandText = "INSERT INTO metrics_samples VALUES ($payload);";
                command.Parameters.AddWithValue("$payload", payload);
                await command.ExecuteNonQueryAsync(token);
            });
            CollectionAssert.AreEqual(payload, await ReadSampleAsync(right));

            var documents = a.Documents!;
            var head = documents.ListMetadata(Path.Combine(a.DatabasePath, "plugin-sql") + Path.DirectorySeparatorChar)
                .Single(item => Path.GetFileName(item.Path) == "head.json").Path;
            var root = Path.GetDirectoryName(head)!;
            var pages = Path.Combine(root, "pages") + Path.DirectorySeparatorChar;
            var version = documents.Stat(head)!.Version;
            var before = documents.ListMetadata(pages).ToDictionary(page => page.Path, page => page.Version);
            Assert.IsTrue(before.Count >= 8, "The BLOB spans multiple 16 KiB pages.");
            await right.WriteAsync((connection, token) => SetMetricAsync(connection, 17, token));
            Assert.AreEqual(17L, await ReadMetricAsync(left));
            Assert.AreNotEqual(version, documents.Stat(head)!.Version);
            var after = documents.ListMetadata(pages);
            var unchanged = after.Count(page => before.GetValueOrDefault(page.Path) == page.Version);
            Assert.IsTrue(unchanged >= 7 && unchanged < after.Count, "A counter update must leave the large sample's pages untouched.");
            Assert.IsFalse(Directory.Exists(Path.GetDirectoryName(a.DatabasePath)));
            Assert.IsFalse(Directory.Exists(Path.GetDirectoryName(b.DatabasePath)));
        }

        using var reopened = profile.Open(profile.Left);
        await using var application = ApplicationDatabase.Create(new CatalogOptions { GlobalRoot = profile.Left });
        var metrics = await OpenMetricsAsync(application);
        Assert.AreEqual(17L, await ReadMetricAsync(metrics));
        CollectionAssert.AreEqual(payload, await ReadSampleAsync(metrics));
        Assert.AreEqual("ok", await metrics.ReadAsync(async (connection, token) =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA integrity_check;";
            return (string)(await command.ExecuteScalarAsync(token))!;
        }));
        Assert.IsFalse(Directory.Exists(Path.GetDirectoryName(application.DatabasePath)));
    }

    [TestMethod]
    public async Task PluginSqlWritesOnDifferentHostsDoNotConflictAcrossPlugins()
    {
        using var profile = new TestProfile();
        using var first = profile.Open(profile.Left);
        using var second = profile.Open(profile.Right);
        await using var a = ApplicationDatabase.Create(new CatalogOptions { GlobalRoot = profile.Left });
        await using var b = ApplicationDatabase.Create(new CatalogOptions { GlobalRoot = profile.Right });
        var metrics = await OpenMetricsAsync(a);
        const string key = "Sample:Sample.Plugin";
        var sample = new PluginDatabase(b, key);
        var table = sample.TablePrefix + "notes";
        await sample.MigrateAsync(1, async (connection, _, _, token) =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"CREATE TABLE {table} (note TEXT);";
            await command.ExecuteNonQueryAsync(token);
        });

        await metrics.WriteAsync(async (connection, token) =>
        {
            await SetMetricAsync(connection, 11, token);
            await sample.WriteAsync(async (peer, peerToken) =>
            {
                await using var command = peer.CreateCommand();
                command.CommandText = $"INSERT INTO {table} VALUES ('kept');";
                await command.ExecuteNonQueryAsync(peerToken);
            }, token);
        });

        Assert.AreEqual(11L, await ReadMetricAsync(await OpenMetricsAsync(b)));
        var reopened = new PluginDatabase(a, key);
        Assert.AreEqual("kept", await reopened.ReadAsync(async (connection, token) =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT note FROM {table};";
            return (string)(await command.ExecuteScalarAsync(token))!;
        }));
        CollectionAssert.AreEqual(new[] { table }, (await a.ListTablesAsync(reopened.TablePrefix)).ToArray());
        CollectionAssert.AreEqual(new[] { table }, (await a.DropTablesAsync(reopened.Owner, reopened.TablePrefix)).ToArray());
        Assert.IsEmpty(await b.ListTablesAsync(sample.TablePrefix));
        Assert.AreEqual(11L, await ReadMetricAsync(metrics));
    }

    [TestMethod]
    public async Task PluginSqlReaderRejectsAPageNewerThanItsInitialHead()
    {
        using var profile = new TestProfile();
        using var first = profile.Open(profile.Left);
        using var second = profile.Open(profile.Right);
        await using var a = ApplicationDatabase.Create(new CatalogOptions { GlobalRoot = profile.Left });
        await using var b = ApplicationDatabase.Create(new CatalogOptions { GlobalRoot = profile.Right });
        var left = await OpenMetricsAsync(a);
        var right = await OpenMetricsAsync(b);
        await Assert.ThrowsExactlyAsync<ProfileConflictException>(async () =>
            await left.ReadAsync(async (connection, token) =>
            {
                // The reader has loaded its head, but has not yet requested the counter page.
                await right.WriteAsync((peer, peerToken) => SetMetricAsync(peer, 23, peerToken), token);
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT n FROM metrics_counter;";
                return (long)(await command.ExecuteScalarAsync(token))!;
            }));
        Assert.AreEqual(23L, await ReadMetricAsync(left));
    }

    [TestMethod]
    public async Task PluginSqlCallbacksRollBackAndRejectAStaleWriterWithoutExposingUncommittedRows()
    {
        using var profile = new TestProfile();
        using var first = profile.Open(profile.Left);
        using var second = profile.Open(profile.Right);
        await using var a = ApplicationDatabase.Create(new CatalogOptions { GlobalRoot = profile.Left });
        await using var b = ApplicationDatabase.Create(new CatalogOptions { GlobalRoot = profile.Right });
        var left = await OpenMetricsAsync(a);
        var right = await OpenMetricsAsync(b);
        var failure = new InvalidOperationException("Abort this plugin transaction.");
        var thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
            await left.WriteAsync(async (connection, token) =>
            {
                await SetMetricAsync(connection, 10, token);
                throw failure;
            }));
        Assert.AreSame(failure, thrown);
        Assert.AreEqual(0L, await ReadMetricAsync(left));
        Assert.AreEqual(0L, await ReadMetricAsync(right));

        // The second host publishes its transaction while the first host is still inside the plugin callback.
        var attempts = 0;
        await Assert.ThrowsExactlyAsync<ProfileConflictException>(async () =>
            await left.WriteAsync(async (connection, token) =>
            {
                attempts++;
                await SetMetricAsync(connection, 11, token);
                Assert.AreEqual(0L, await ReadMetricAsync(right));
                await right.WriteAsync((peer, peerToken) => SetMetricAsync(peer, 12, peerToken), token);
            }));
        Assert.AreEqual(1, attempts, "A conflicting plugin callback must not be replayed.");
        Assert.AreEqual(12L, await ReadMetricAsync(left));
        Assert.AreEqual(12L, await ReadMetricAsync(right));
    }

    private static async Task<IPluginDatabase> OpenMetricsAsync(IApplicationDatabase application)
    {
        IPluginDatabase metrics = new PluginDatabase(application, "builtin:metrics");
        // Deliberately no IF NOT EXISTS. Reopening must use the persisted schema version.
        await metrics.MigrateAsync(1, async (connection, from, to, token) =>
        {
            Assert.AreEqual(0, from);
            Assert.AreEqual(1, to);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE metrics_counter (n INTEGER NOT NULL);
                INSERT INTO metrics_counter VALUES (0);
                CREATE TABLE metrics_samples (payload BLOB NOT NULL);
                """;
            await command.ExecuteNonQueryAsync(token);
        });
        return metrics;
    }

    private static async ValueTask SetMetricAsync(SqliteConnection connection, long value, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE metrics_counter SET n = $value;";
        command.Parameters.AddWithValue("$value", value);
        Assert.AreEqual(1, await command.ExecuteNonQueryAsync(token));
    }

    private static ValueTask<long> ReadMetricAsync(IPluginDatabase metrics)
        => metrics.ReadAsync(async (connection, token) =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT n FROM metrics_counter;";
            return (long)(await command.ExecuteScalarAsync(token))!;
        });

    private static ValueTask<byte[]> ReadSampleAsync(IPluginDatabase metrics)
        => metrics.ReadAsync(async (connection, token) =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT payload FROM metrics_samples;";
            return (byte[])(await command.ExecuteScalarAsync(token))!;
        });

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

    [TestMethod]
    public async Task SearchQueriesLiveChunksAndTracksVectorChangesAcrossClients()
    {
        using var profile = new TestProfile();
        using var first = profile.Open(profile.Left);
        using var second = profile.Open(profile.Right);
        var left = new CatalogOptions { GlobalRoot = profile.Left };
        var right = new CatalogOptions { GlobalRoot = profile.Right };
        await using var writer = new CodeAlta.Search.SearchIndexStore(left.SearchDatabasePath);
        await using var reader = new CodeAlta.Search.SearchIndexStore(right.SearchDatabasePath);
        var now = DateTimeOffset.UtcNow;
        var source = new CodeAlta.Search.SearchSourceState("journal:s1", "v1", null, null, 123, null, now);
        var message = new CodeAlta.Search.SearchDocument("msg:s1/1", CodeAlta.Search.SearchKind.Message,
            "Cleanup", "Remove the stale worktree", now) { ProjectId = "p1", SessionId = "s1" };
        Assert.AreEqual(1, await writer.ApplyAsync(new(source, [message]) { Complete = true }));
        Assert.AreEqual(123L, (await reader.ListSourcesAsync("journal:")).Single().Offset);
        var documents = second.Documents!;
        var chunks = Path.Combine(right.SearchDatabasePath, "chunks") + Path.DirectorySeparatorChar;
        var text = new ProfileFilter("Terms", "stale worktr*", ProfileComparison.Search);
        Assert.HasCount(1, documents.Query(chunks, text, new ProfileFilter("Info.SessionId", "s1")));
        Assert.IsEmpty(documents.Query(chunks, text, new ProfileFilter("Info.SessionId", "s2")));

        var set = await writer.OpenVectorSetAsync(new("model", "v1", 4, "", "test"));
        await using var meaning = new CodeAlta.Search.SearchMeaningIndex(reader);
        await meaning.LoadAsync();
        var missing = (await reader.ListMissingVectorsAsync(set.Id, 10)).Single();
        var vector = new float[] { 1, 0, 0, 0 };
        await writer.PutVectorsAsync(set.Id, [new(missing.EmbedHash, vector)]);
        var scope = new CodeAlta.Search.SearchScope { ProjectId = "p1" };
        Assert.AreEqual(missing.ChunkId, (await meaning.SearchAsync(vector, scope, 5)).Single().ChunkId);
        await writer.DeleteSourcesAsync([source.Key]);
        Assert.IsEmpty(await meaning.SearchAsync(vector, scope, 5));
        Assert.IsEmpty(documents.Query(chunks, text));
        Assert.IsFalse(Directory.Exists(Path.GetDirectoryName(left.SearchDatabasePath)));
        Assert.IsFalse(Directory.Exists(Path.GetDirectoryName(right.SearchDatabasePath)));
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

        public IProfileStorageSession Open(string root, bool includeProject = false, string? keyFile = null, string? nativeRoot = null)
            => ProfileStorage.Open(root, key => key switch
            {
                "CODEALTA_RAVENDB_PROJECTS" when includeProject => Project,
                "CODEALTA_RAVENDB_KEY_FILE" => keyFile,
                "CODEALTA_RAVENDB_NATIVE_ROOT" => nativeRoot,
                _ => _environment.GetValueOrDefault(key),
            });
        public void Dispose() => _directory.Delete(recursive: true);
    }
}
