using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Secrets;
using CodeAlta.Core.IO;
using CodeAlta.Core.Storage;
using CodeAlta.NativeEngines;
using CodeAlta.Plugins;
using CodeAlta.Plugins.Abstractions;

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
    [DataRow("head.json")]
    [DataRow("owners/metrics_.json")]
    public void EarlierPluginSqlRequiresAFreshProfileAndLeavesTheOldDataIntact(string marker)
    {
        using var profile = new TestProfile();
        using var first = profile.Open(profile.Left);
        using var peer = profile.Open(profile.Right);
        var left = new CatalogOptions { GlobalRoot = profile.Left };
        var right = new CatalogOptions { GlobalRoot = profile.Right };
        var head = Path.Combine(left.ApplicationDatabasePath, "plugin-sql", marker.Replace('/', Path.DirectorySeparatorChar));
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
    public async Task PluginRecordsAreQueryableDocumentsAcrossPeersAndReopen()
    {
        using var profile = new TestProfile();
        using var http = new HttpClient();
        var body = RandomNumberGenerator.GetBytes(128 * 1024 + 37);
        const string id = "release/1/É😀";
        string version;
        using (var left = profile.Open(profile.Left))
        using (var right = profile.Open(profile.Right))
        {
            await using var a = ApplicationDatabase.Create(new CatalogOptions { GlobalRoot = profile.Left });
            await using var b = ApplicationDatabase.Create(new CatalogOptions { GlobalRoot = profile.Right });
            var first = Metrics(a);
            var peer = Metrics(b);
            version = await first.PutAsync(id, new("Day one", 12, body), "");
            var root = a.DatabasePath + Path.DirectorySeparatorChar;
            var stored = a.Documents!.ListMetadata(root).Single();
            Assert.AreEqual(version, stored.Version);
            var relative = Path.GetRelativePath(profile.Left, stored.Path).Replace(Path.DirectorySeparatorChar, '/');
            using var response = JsonDocument.Parse(await http.GetByteArrayAsync(profile.DocumentUrl(relative)));
            var document = response.RootElement.GetProperty("Results")[0];
            Assert.AreEqual("CodeAltaPluginRecords", document.GetProperty("@metadata").GetProperty("@collection").GetString());
            var data = document.GetProperty("Data");
            Assert.AreEqual("plugin:metrics", data.GetProperty("Plugin").GetString());
            Assert.AreEqual("readings", data.GetProperty("Collection").GetString());
            Assert.AreEqual(id, data.GetProperty("Id").GetString());
            Assert.AreEqual(12, data.GetProperty("Value").GetProperty("Count").GetInt32());

            await peer.PutAsync("next", new("Day two", 4, []), "");
            await peer.PutAsync("other", new("Week two", 12, []), "");
            var selected = await peer.QueryAsync([
                new ProfileFilter("Name", "Day", ProfileComparison.StartsWith),
                new ProfileFilter("Count", 10, ProfileComparison.AtLeast)
            ]);
            Assert.AreEqual(id, selected.Single().Id);
            Assert.AreEqual(version, selected.Single().Version);
            CollectionAssert.AreEqual(body, selected.Single().Value.Payload);
            Assert.IsFalse(Directory.Exists(Path.GetDirectoryName(a.DatabasePath)));
            Assert.IsFalse(Directory.Exists(Path.GetDirectoryName(b.DatabasePath)));
        }

        using var reopened = profile.Open(profile.Left);
        await using var application = ApplicationDatabase.Create(new CatalogOptions { GlobalRoot = profile.Left });
        var restored = await Metrics(application).GetAsync(id);
        Assert.IsNotNull(restored);
        Assert.AreEqual(version, restored.Version);
        CollectionAssert.AreEqual(body, restored.Value.Payload);
        Assert.IsEmpty(application.Documents!.ListMetadata(Path.Combine(application.DatabasePath, "plugin-sql") + Path.DirectorySeparatorChar));
    }

    [TestMethod]
    public async Task ConcurrentPluginRecordsHaveIndependentVersionsAndRejectStaleBatches()
    {
        using var profile = new TestProfile();
        using var first = profile.Open(profile.Left);
        using var second = profile.Open(profile.Right);
        await using var a = ApplicationDatabase.Create(new CatalogOptions { GlobalRoot = profile.Left });
        await using var b = ApplicationDatabase.Create(new CatalogOptions { GlobalRoot = profile.Right });
        IPluginDatabase db = new PluginDatabase(a, "builtin:metrics");
        var readings = db.Collection("readings", RavenRecordJson.Default.PluginReading);
        var archive = db.Collection("archive", RavenRecordJson.Default.PluginReading);
        var peer = Metrics(b);
        var other = Metrics(b, "builtin:other");
        var old = await readings.PutAsync("a", new("Original", 1, []), "");
        var otherVersion = await readings.PutAsync("b", new("Independent", 2, []), "");
        await Task.WhenAll(
            peer.PutAsync("a", new("Winner", 3, []), old).AsTask(),
            readings.PutAsync("b", new("Edited", 4, []), otherVersion).AsTask(),
            other.PutAsync("a", new("Another plugin", 5, []), "").AsTask());
        await Assert.ThrowsExactlyAsync<ProfileConflictException>(async () =>
            await db.CommitAsync([archive.Put("copy", new("Lost", 6, []), ""), readings.Delete("a", old)]));
        Assert.IsNull(await archive.GetAsync("copy"));
        Assert.AreEqual(3, (await readings.GetAsync("a"))!.Value.Count);
        Assert.AreEqual(4, (await peer.GetAsync("b"))!.Value.Count);
        await Assert.ThrowsExactlyAsync<ProfileConflictException>(async () =>
            await peer.PutAsync("b", new("Duplicate", 0, []), ""));
        var versions = await db.CommitAsync([archive.Put("copy", new("Saved", 6, []), ""), readings.Delete("b")]);
        Assert.AreEqual(versions[0], (await archive.GetAsync("copy"))!.Version);
        Assert.IsNull(versions[1]);
        Assert.IsNull(await peer.GetAsync("b"));

        await a.DropTablesAsync("plugin:metrics", "metrics_");
        Assert.IsEmpty(await peer.QueryAsync([]));
        Assert.IsEmpty(await archive.QueryAsync([]));
        Assert.AreEqual(5, (await other.GetAsync("a"))!.Value.Count);
    }

    [TestMethod]
    public async Task FilteredRecordQueriesPageAcrossTheCollectionAndRespectOrdinalOrder()
    {
        using var profile = new TestProfile();
        using var storage = profile.Open(profile.Left);
        await using var application = ApplicationDatabase.Create(new CatalogOptions { GlobalRoot = profile.Left });
        IPluginDatabase db = new PluginDatabase(application, "builtin:metrics");
        var readings = db.Collection("readings", RavenRecordJson.Default.PluginReading);
        await db.CommitAsync(Enumerable.Range(0, 133)
            .Select(i => readings.Put($"item-{i:D3}", new("alpha", i, []), "")).ToArray());
        await readings.PutAsync("excluded", new("Beta", 100, []));
        var selected = await readings.QueryAsync([
            new ProfileFilter("Count", 3, ProfileComparison.AtLeast),
            new ProfileFilter("Name", "Z", ProfileComparison.Greater)
        ]);
        Assert.HasCount(130, selected);
        Assert.AreEqual("item-003", selected[0].Id);
        Assert.AreEqual("item-132", selected[^1].Id);
    }

    private static PluginCollection<PluginReading> Metrics(IApplicationDatabase application, string key = "builtin:metrics")
        => new PluginDatabase(application, key).Collection("readings", RavenRecordJson.Default.PluginReading);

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

internal sealed record PluginReading(string Name, int Count, byte[] Payload);

[JsonSerializable(typeof(PluginReading))]
internal sealed partial class RavenRecordJson : JsonSerializerContext;
