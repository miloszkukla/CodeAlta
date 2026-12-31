using CodeAlta.Catalog;
using CodeAlta.Core.Storage;
using CodeAlta.Plugins.Abstractions;
using Microsoft.Data.Sqlite;

namespace CodeAlta.Plugins.Tests;

[TestClass]
public sealed class DocumentPluginDatabaseTests
{
    [TestMethod]
    public async Task SqliteCallbacks_RoundTripParametersAndMultiPageBlobsWithoutALocalDatabase()
    {
        using var temp = new TestTempDirectory();
        await using var application = PrivateApplicationDatabase.Create(temp.Path, inMemory: true);
        const string key = "Sample:Sample.Plugin";
        IPluginDatabase plugin = new PluginDatabase(application.Database, key);
        Assert.IsTrue(plugin.HasDatabase);
        var table = plugin.TablePrefix + "items";
        await plugin.MigrateAsync(1, (connection, _, _, token) => ExecuteAsync(connection,
            $"CREATE TABLE {table} (name TEXT PRIMARY KEY, payload BLOB NOT NULL, note TEXT);", token));

        const string name = "L'été ☀";
        var payload = new byte[131_073];
        new Random(42).NextBytes(payload);
        await plugin.WriteAsync(async (connection, token) =>
        {
            using var command = new SqliteCommand($"""
                INSERT INTO {table} VALUES ($name, $payload, $note)
                ON CONFLICT(name) DO UPDATE SET payload = excluded.payload;
                """, connection);
            command.Parameters.AddWithValue("$name", name);
            var bytes = command.Parameters.Add("$payload", SqliteType.Blob);
            bytes.Value = Array.Empty<byte>();
            command.Parameters.AddWithValue("$note", DBNull.Value);
            command.Prepare();
            Assert.AreEqual(1, await command.ExecuteNonQueryAsync(token));
            bytes.Value = payload;
            Assert.AreEqual(1, await command.ExecuteNonQueryAsync(token));
        });

        IPluginDatabase reopened = new PluginDatabase(application.Database, key);
        var result = await reopened.ReadAsync(async (connection, token) =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT name, payload, note FROM {table} WHERE name = $name;";
            command.Parameters.AddWithValue("$name", name);
            using var reader = await command.ExecuteReaderAsync(token);
            Assert.IsTrue(await reader.ReadAsync(token));
            Assert.AreEqual(name, reader.GetString(0));
            Assert.IsTrue(reader.IsDBNull(2));
            var content = reader.GetFieldValue<byte[]>(1);
            Assert.IsFalse(await reader.ReadAsync(token));
            return content;
        });

        CollectionAssert.AreEqual(payload, result);
        CollectionAssert.AreEqual(new[] { table }, (await application.Database.ListTablesAsync(reopened.TablePrefix)).ToArray());
        Assert.IsFalse(File.Exists(application.Database.DatabasePath));
        Assert.IsEmpty(Directory.GetFiles(application.Directory, "*.sqlite3*"));
    }

    [TestMethod]
    public async Task Migration_RollsBackSchemaAndDataTogetherAndRecordsOnlySuccessfulVersions()
    {
        using var temp = new TestTempDirectory();
        await using var application = PrivateApplicationDatabase.Create(temp.Path, inMemory: true);
        var plugin = await CreateCounterAsync(application.Database);
        await Assert.ThrowsExactlyAsync<SqliteException>(async () =>
            await plugin.MigrateAsync(2, (connection, _, _, token) => ExecuteAsync(connection, """
                CREATE TABLE sample_notes (text TEXT);
                UPDATE sample_counter SET n = 99;
                INSERT INTO missing_table VALUES (1);
                """, token)));

        Assert.AreEqual(1, await application.Database.GetVersionAsync("plugin:sample"));
        Assert.AreEqual(1L, await ReadCounterAsync(plugin));
        CollectionAssert.AreEqual(new[] { "sample_counter" }, (await application.Database.ListTablesAsync(plugin.TablePrefix)).ToArray());
        var migrations = 0;
        ValueTask Upgrade(SqliteConnection connection, int from, int to, CancellationToken token)
        {
            migrations++;
            Assert.AreEqual(1, from);
            Assert.AreEqual(2, to);
            return ExecuteAsync(connection, "CREATE TABLE sample_notes (text TEXT);", token);
        }

        await plugin.MigrateAsync(2, Upgrade);
        IPluginDatabase reopened = new PluginDatabase(application.Database, "builtin:sample");
        await reopened.MigrateAsync(2, Upgrade);
        await Assert.ThrowsExactlyAsync<ApplicationDatabaseNewerVersionException>(async () => await reopened.MigrateAsync(1, Upgrade));
        Assert.AreEqual(1, migrations);
        Assert.AreEqual(2, await application.Database.GetVersionAsync("plugin:sample"));
    }

    [TestMethod]
    public async Task SeparateDatabases_EnforceMigrationPrefixesAndDropOnlyTheSelectedPlugin()
    {
        using var temp = new TestTempDirectory();
        await using var application = PrivateApplicationDatabase.Create(temp.Path, inMemory: true);
        var database = application.Database;
        var sample = await CreateCounterAsync(database);
        IPluginDatabase other = new PluginDatabase(database, "builtin:other");
        await other.MigrateAsync(1, (connection, _, _, token) => ExecuteAsync(connection, """
            CREATE TABLE other_rows (id INTEGER PRIMARY KEY);
            CREATE INDEX other_by_id ON other_rows (id);
            CREATE VIEW other_ids AS SELECT id FROM other_rows;
            """, token));

        await Assert.ThrowsExactlyAsync<SqliteException>(async () => await ReadCounterAsync(other));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
            await other.MigrateAsync(2, (connection, _, _, token) => ExecuteAsync(connection, "CREATE TABLE loose (id INTEGER);", token)));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
            await database.DropTablesAsync("plugin:sample", other.TablePrefix));

        Assert.AreEqual(1, await database.GetVersionAsync("plugin:other"));
        CollectionAssert.AreEqual(new[] { "other_rows" }, (await database.ListTablesAsync(other.TablePrefix)).ToArray());
        CollectionAssert.AreEqual(new[] { "other_rows" }, (await database.DropTablesAsync("plugin:other", other.TablePrefix)).ToArray());
        Assert.IsEmpty(await database.ListTablesAsync(other.TablePrefix));
        Assert.AreEqual(0, await database.GetVersionAsync("plugin:other"));
        Assert.IsNull(database.Documents!.Get(Path.Combine(database.DatabasePath, "plugin-sql", "owners", "other_.json")));
        await other.MigrateAsync(1, (connection, _, _, token) => ExecuteAsync(connection, "CREATE TABLE other_new (id INTEGER);", token));
        CollectionAssert.AreEqual(new[] { "other_new" }, (await database.ListTablesAsync(other.TablePrefix)).ToArray());
        Assert.AreEqual(1, await database.GetVersionAsync("plugin:sample"));
        Assert.AreEqual(1L, await ReadCounterAsync(sample));
    }

    [TestMethod]
    public async Task MixedDatabaseLayouts_RefuseToHidePluginData()
    {
        using var temp = new TestTempDirectory();
        await using var application = PrivateApplicationDatabase.Create(temp.Path, inMemory: true);
        var database = application.Database;
        await CreateCounterAsync(database);
        var documents = database.Documents!;
        var root = Path.Combine(database.DatabasePath, "plugin-sql");
        var head = documents.List(root + Path.DirectorySeparatorChar).Single(item => Path.GetFileName(item.Path) == "head.json");
        documents.Commit([new(Path.Combine(root, "head.json"), head.Content, "", Json: true)]);
        using var registration = ProfileDocuments.Register(application.Directory, documents);
        await using var reopened = new ApplicationDatabase(new ApplicationDatabaseOptions { DatabasePath = database.DatabasePath });
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await CreateCounterAsync(reopened));
    }

    [TestMethod]
    public async Task SharedDatabaseFromEarlierBuild_RemainsReadableAndEnforcesMigrationPrefixes()
    {
        using var temp = new TestTempDirectory();
        await using var application = PrivateApplicationDatabase.Create(temp.Path, inMemory: true);
        var database = application.Database;
        var sample = await CreateCounterAsync(database);
        await sample.WriteAsync((connection, token) => ExecuteAsync(connection, "UPDATE sample_counter SET n = 23;", token));
        var documents = database.Documents!;
        var root = Path.Combine(database.DatabasePath, "plugin-sql") + Path.DirectorySeparatorChar;
        // Recreate the old layout, with head.json and pages/ directly below plugin-sql/.
        var changes = new List<ProfileChange>();
        foreach (var item in documents.List(root))
        {
            changes.Add(new(item.Path, null, item.Version));
            var relative = item.Path[root.Length..];
            if (!relative.StartsWith("owners" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                changes.Add(new(root + relative[(relative.IndexOf(Path.DirectorySeparatorChar) + 1)..], item.Content, "", Json: true));
        }
        documents.Commit(changes);

        using var registration = ProfileDocuments.Register(application.Directory, documents);
        await using var reopened = new ApplicationDatabase(new ApplicationDatabaseOptions { DatabasePath = database.DatabasePath });
        var existing = await CreateCounterAsync(reopened);
        Assert.AreEqual(23L, await ReadCounterAsync(existing));
        CollectionAssert.AreEqual(new[] { "sample_counter" }, (await reopened.ListTablesAsync(existing.TablePrefix)).ToArray());
        var other = new PluginDatabase(reopened, "builtin:other");
        foreach (var sql in new[] { "DROP TABLE sample_counter;", "CREATE INDEX other_index ON sample_counter(n);" })
        {
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
                await other.MigrateAsync(1, (connection, _, _, token) => ExecuteAsync(connection, sql, token)), sql);
        }
        Assert.AreEqual(23L, await ReadCounterAsync(existing));
        Assert.AreEqual(0, await reopened.GetVersionAsync(other.Owner));
    }

    [TestMethod]
    public async Task MixedPluginStorage_ListsAndDropsNativeCollectionsAndSqlTablesTogether()
    {
        using var temp = new TestTempDirectory();
        await using var backing = PrivateApplicationDatabase.Create(temp.Path, inMemory: true);
        var documents = new FailingDocuments(backing.Database.Documents!);
        using var registration = ProfileDocuments.Register(backing.Directory, documents);
        await using var database = new ApplicationDatabase(new ApplicationDatabaseOptions { DatabasePath = backing.Database.DatabasePath });
        var plugin = await CreateCounterAsync(database);
        var note = Path.Combine(database.DatabasePath, "plugins", plugin.TablePrefix, "notes", "one.json");
        var version = documents.Commit([new(note, "{}"u8.ToArray(), "", Json: true)])[0];
        var expected = new[] { "sample_counter", "sample_notes" };
        CollectionAssert.AreEqual(expected, (await database.ListTablesAsync(plugin.TablePrefix)).ToArray());

        var failure = new IOException("Cannot publish the SQL change.");
        documents.CommitFailure = failure;
        var caught = await Assert.ThrowsExactlyAsync<IOException>(async () =>
            await database.DropTablesAsync("plugin:sample", plugin.TablePrefix));
        Assert.AreSame(failure, caught);
        Assert.AreEqual(version, documents.Get(note)!.Version);
        Assert.AreEqual(1L, await ReadCounterAsync(plugin));
        Assert.AreEqual(1, await database.GetVersionAsync("plugin:sample"));

        CollectionAssert.AreEquivalent(expected, (await database.DropTablesAsync("plugin:sample", plugin.TablePrefix)).ToArray());
        Assert.IsNull(documents.Get(note));
        Assert.IsEmpty(await database.ListTablesAsync(plugin.TablePrefix));
        Assert.AreEqual(0, await database.GetVersionAsync("plugin:sample"));
    }

    [TestMethod]
    public async Task MissingHeader_DoesNotReinitializeCommittedPages()
    {
        using var temp = new TestTempDirectory();
        await using var application = PrivateApplicationDatabase.Create(temp.Path, inMemory: true);
        var database = application.Database;
        var plugin = await CreateCounterAsync(database);
        var documents = database.Documents!;
        var head = documents.List(Path.Combine(database.DatabasePath, "plugin-sql") + Path.DirectorySeparatorChar)
            .Single(doc => Path.GetFileName(doc.Path) == "head.json");
        documents.Commit([new(head.Path, null, head.Version)]);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await CreateCounterAsync(database));
        Assert.IsNull(documents.Get(head.Path));
        documents.Commit([new(head.Path, head.Content, "", Json: true)]);
        Assert.AreEqual(1L, await ReadCounterAsync(plugin));
    }

    [TestMethod]
    public async Task Read_IsReadOnlyAndSeesThePreviousCommitInsideAWrite()
    {
        using var temp = new TestTempDirectory();
        await using var application = PrivateApplicationDatabase.Create(temp.Path, inMemory: true);
        var plugin = await CreateCounterAsync(application.Database);
        var failure = await Assert.ThrowsExactlyAsync<SqliteException>(async () =>
            await plugin.ReadAsync(async (connection, token) =>
            {
                await ExecuteAsync(connection, "DELETE FROM sample_counter;", token);
                return 0;
            }));
        Assert.AreEqual(8, failure.SqliteErrorCode); // SQLITE_READONLY

        var write = plugin.WriteAsync(async (connection, token) =>
        {
            await ExecuteAsync(connection, "UPDATE sample_counter SET n = 2;", token);
            Assert.AreEqual(1L, await ReadCounterAsync(plugin, token));
        });
        await write.AsTask().WithinAsync(TestTime.Seconds(10));
        Assert.AreEqual(2L, await ReadCounterAsync(plugin));
    }

    [TestMethod]
    public async Task NestedWrite_IsRejectedAndRollsBackTheOuterWrite()
    {
        using var temp = new TestTempDirectory();
        await using var application = PrivateApplicationDatabase.Create(temp.Path, inMemory: true);
        var plugin = await CreateCounterAsync(application.Database);
        using var deadline = new CancellationTokenSource(TestTime.Seconds(10));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
            await plugin.WriteAsync(async (connection, token) =>
            {
                await ExecuteAsync(connection, "UPDATE sample_counter SET n = 2;", token);
                await plugin.WriteAsync((_, _) => ValueTask.CompletedTask, token);
            }, deadline.Token));

        Assert.AreEqual(1L, await ReadCounterAsync(plugin));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task QueuedWrite_CancellationPreventsTheCallbackFromRunning(bool cancelPlugin)
    {
        using var temp = new TestTempDirectory();
        await using var application = PrivateApplicationDatabase.Create(temp.Path, inMemory: true);
        var plugin = await CreateCounterAsync(application.Database);
        using var cancellation = new CancellationTokenSource();
        IPluginDatabase other = new PluginDatabase(application.Database, "builtin:other", cancelPlugin ? cancellation.Token : default);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = plugin.WriteAsync(async (_, _) =>
        {
            started.SetResult();
            await release.Task;
        }).AsTask();
        var ran = false;
        try
        {
            await started.Task.WithinAsync(TestTime.Seconds(10));
            var queued = other.WriteAsync((_, _) =>
            {
                ran = true;
                return ValueTask.CompletedTask;
            }, cancelPlugin ? default : cancellation.Token).AsTask();
            await cancellation.CancelAsync();
            await Assert.ThrowsAsync<OperationCanceledException>(() => queued.WithinAsync(TestTime.Seconds(10)));
        }
        finally
        {
            release.TrySetResult();
            await holder.WithinAsync(TestTime.Seconds(10));
        }

        Assert.IsFalse(ran);
    }

    [TestMethod]
    public async Task FailedCommit_LeavesThePreviousStateAndReleasesTheWriter()
    {
        using var temp = new TestTempDirectory();
        await using var application = PrivateApplicationDatabase.Create(temp.Path, inMemory: true);
        var plugin = await CreateCounterAsync(application.Database);
        await plugin.MigrateAsync(2, (connection, _, _, token) => ExecuteAsync(connection, """
            CREATE TABLE sample_parent (id INTEGER PRIMARY KEY);
            CREATE TABLE sample_child (parent INTEGER REFERENCES sample_parent(id) DEFERRABLE INITIALLY DEFERRED);
            """, token));

        var returned = false;
        var failure = await Assert.ThrowsExactlyAsync<SqliteException>(async () =>
            await plugin.WriteAsync(async (connection, token) =>
            {
                await ExecuteAsync(connection, "UPDATE sample_counter SET n = 9; INSERT INTO sample_child VALUES (42);", token);
                returned = true;
            }));
        Assert.IsTrue(returned, "Only COMMIT checks the deferred constraint.");
        Assert.AreEqual(19, failure.SqliteErrorCode); // SQLITE_CONSTRAINT
        Assert.AreEqual(1L, await ReadCounterAsync(plugin));
        await plugin.WriteAsync((connection, token) => ExecuteAsync(connection, "UPDATE sample_counter SET n = 3;", token));
        Assert.AreEqual(3L, await ReadCounterAsync(plugin));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task StoreFailure_ReachesTheCallerAndLeavesTheNextTransactionUsable(bool duringCommit)
    {
        using var temp = new TestTempDirectory();
        await using var backing = PrivateApplicationDatabase.Create(temp.Path, inMemory: true);
        var documents = new FailingDocuments(backing.Database.Documents!);
        using var registration = ProfileDocuments.Register(backing.Directory, documents);
        await using var database = new ApplicationDatabase(new ApplicationDatabaseOptions { DatabasePath = backing.Database.DatabasePath });
        var plugin = await CreateCounterAsync(database);
        var failure = new IOException("Document storage unavailable.");
        var caught = await Assert.ThrowsExactlyAsync<IOException>(async () =>
        {
            if (duringCommit)
            {
                await plugin.WriteAsync(async (connection, token) =>
                {
                    await ExecuteAsync(connection, "UPDATE sample_counter SET n = 9;", token);
                    documents.CommitFailure = failure;
                });
            }
            else
            {
                documents.ReadFailure = failure;
                await ReadCounterAsync(plugin);
            }
        });

        Assert.AreSame(failure, caught);
        Assert.AreEqual(1L, await ReadCounterAsync(plugin));
        await plugin.WriteAsync((connection, token) => ExecuteAsync(connection, "UPDATE sample_counter SET n = 4;", token));
        Assert.AreEqual(4L, await ReadCounterAsync(plugin));
    }

    private sealed class FailingDocuments(IProfileDocuments inner) : IProfileDocuments
    {
        public IOException? CommitFailure { get; set; }
        public IOException? ReadFailure { get; set; }

        public ProfileDocument? Get(string path)
        {
            // Fail the VFS read, after the managed code has already loaded the head.
            if (ReadFailure is { } failure && Path.GetFileName(Path.GetDirectoryName(path)) == "pages")
            {
                ReadFailure = null;
                throw failure;
            }
            return inner.Get(path);
        }

        public IReadOnlyList<ProfileDocument> List(string prefix) => inner.List(prefix);

        public IReadOnlyList<string?> Commit(IReadOnlyList<ProfileChange> changes)
        {
            if (CommitFailure is not { } failure || !changes.Any(change => Path.GetFileName(change.Path) == "head.json"))
                return inner.Commit(changes);
            CommitFailure = null;
            throw failure;
        }
    }

    private static async Task<IPluginDatabase> CreateCounterAsync(IApplicationDatabase database)
    {
        IPluginDatabase plugin = new PluginDatabase(database, "builtin:sample");
        await plugin.MigrateAsync(1, (connection, _, _, token) =>
            ExecuteAsync(connection, "CREATE TABLE sample_counter (n INTEGER); INSERT INTO sample_counter VALUES (1);", token));
        return plugin;
    }

    private static ValueTask<long> ReadCounterAsync(IPluginDatabase plugin, CancellationToken cancellationToken = default)
        => plugin.ReadAsync(async (connection, token) =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT n FROM sample_counter;";
            return Convert.ToInt64(await command.ExecuteScalarAsync(token));
        }, cancellationToken);

    private static async ValueTask ExecuteAsync(SqliteConnection connection, string sql, CancellationToken token)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(token);
    }
}
