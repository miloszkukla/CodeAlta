using System.Text.Json.Serialization;
using CodeAlta.Catalog;
using CodeAlta.Core.Storage;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugins.Tests;

[TestClass]
public sealed class PluginRecordTests
{
    private const string Plugin = "builtin:sample";
    private static PluginRecordTestJsonContext Json => PluginRecordTestJsonContext.Default;

    [TestMethod]
    public async Task LocalRecordsLeaveAnExistingPluginRecordsTableIntact()
    {
        using var temp = new TestTempDirectory();
        await using var application = PrivateApplicationDatabase.Create(temp.Path, inMemory: false);
        var database = application.Database;
        await database.WriteAsync("plugin:sample", async (connection, token) =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE sample_records (title TEXT); INSERT INTO sample_records VALUES ('Original');";
            await command.ExecuteNonQueryAsync(token);
        });

        var notes = new PluginDatabase(database, Plugin).Collection("notes", Json.PluginTestNote);
        Assert.IsEmpty(await notes.QueryAsync([]));
        await notes.PutAsync("a", new("New", 1));
        Assert.AreEqual("New", (await notes.GetAsync("a"))!.Value.Title);
        var title = await database.ReadAsync<string>("plugin:sample", async (connection, token) =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT title FROM sample_records;";
            return (string)(await command.ExecuteScalarAsync(token))!;
        });
        Assert.AreEqual("Original", title);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ReopeningPreservesExactIdsAndVersions(bool documents)
    {
        using var temp = new TestTempDirectory();
        await using var application = PrivateApplicationDatabase.Create(temp.Path, inMemory: documents);
        IPluginDatabase db = new PluginDatabase(application.Database, Plugin);
        var notes = db.Collection("notes", Json.PluginTestNote);
        const string id = "work/é😀/A";
        const string otherId = "work/é😀/a";
        var original = new PluginTestNote("First", 1);
        Assert.IsNull(await notes.GetAsync(id));
        var first = await notes.PutAsync(id, original, "");
        var other = await notes.PutAsync(otherId, new("Second", 2), "");
        Assert.IsFalse(string.IsNullOrEmpty(first));

        IPluginDatabase reopened = new PluginDatabase(application.Database, Plugin);
        var restored = reopened.Collection("notes", Json.PluginTestNote);
        var record = await restored.GetAsync(id);
        Assert.IsNotNull(record);
        Assert.AreEqual(id, record.Id);
        Assert.AreEqual(original, record.Value);
        Assert.AreEqual(first, record.Version);
        await Assert.ThrowsExactlyAsync<ProfileConflictException>(async () => await restored.PutAsync(id, original, ""));

        var updated = original with { Priority = 3 };
        var next = await restored.PutAsync(id, updated, first);
        Assert.AreNotEqual(first, next);
        await Assert.ThrowsExactlyAsync<ProfileConflictException>(async () => await notes.PutAsync(id, original, first));
        await Assert.ThrowsExactlyAsync<ProfileConflictException>(async () => await notes.DeleteAsync(id, first));
        Assert.AreEqual(updated, (await notes.GetAsync(id))?.Value);
        await notes.DeleteAsync(id, next);
        Assert.IsNull(await restored.GetAsync(id));
        Assert.AreEqual(other, (await restored.GetAsync(otherId))?.Version);
        await restored.DeleteAsync(otherId);
        Assert.IsEmpty(await notes.QueryAsync([]));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AStaleChangeRollsBackTheWholeBatchAcrossCollections(bool documents)
    {
        using var temp = new TestTempDirectory();
        await using var application = PrivateApplicationDatabase.Create(temp.Path, inMemory: documents);
        IPluginDatabase db = new PluginDatabase(application.Database, Plugin);
        var notes = db.Collection("notes", Json.PluginTestNote);
        var counts = db.Collection("counts", Json.PluginTestCount);
        var versions = await db.CommitAsync([notes.Put("a", new("First", 1), ""), counts.Put("a", new(1), "")]);
        Assert.HasCount(2, versions);
        Assert.IsNotNull(versions[0]);
        Assert.IsNotNull(versions[1]);
        Assert.AreEqual(versions[0], (await notes.GetAsync("a"))?.Version);
        Assert.AreEqual(versions[1], (await counts.GetAsync("a"))?.Version);
        var current = await counts.PutAsync("a", new(2), versions[1]);

        await Assert.ThrowsExactlyAsync<ProfileConflictException>(async () => await db.CommitAsync([
            notes.Delete("a", versions[0]),
            notes.Put("b", new("Another", 1), ""),
            counts.Put("a", new(3), versions[1]),
        ]));

        Assert.AreEqual(versions[0], (await notes.GetAsync("a"))?.Version);
        Assert.IsNull(await notes.GetAsync("b"));
        Assert.AreEqual(current, (await counts.GetAsync("a"))?.Version);
        var result = await db.CommitAsync([notes.Delete("a", versions[0]), counts.Put("a", new(3), current)]);
        Assert.HasCount(2, result);
        Assert.IsNull(result[0]);
        Assert.IsNull(await notes.GetAsync("a"));
        var count = await counts.GetAsync("a");
        Assert.IsNotNull(count);
        Assert.AreEqual(result[1], count.Version);
        Assert.AreEqual(new PluginTestCount(3), count.Value);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task QueriesStayInOneCollectionAndUninstallOnlyRemovesTheOwningPlugin(bool documents)
    {
        using var temp = new TestTempDirectory();
        await using var application = PrivateApplicationDatabase.Create(temp.Path, inMemory: documents);
        IPluginDatabase db = new PluginDatabase(application.Database, Plugin);
        IPluginDatabase other = new PluginDatabase(application.Database, "builtin:other");
        var notes = db.Collection("notes", Json.PluginTestNote);
        var archive = db.Collection("archive", Json.PluginTestNote);
        var theirs = other.Collection("notes", Json.PluginTestNote);
        var selected = new PluginTestNote("Work today", 3);
        var version = await notes.PutAsync("a", selected);
        await notes.PutAsync("b", new("Work later", 2));
        await notes.PutAsync("c", new("Personal", 4));
        await archive.PutAsync("a", new("Work last week", 3));
        var retained = await theirs.PutAsync("a", new("Work elsewhere", 4));

        var matches = await notes.QueryAsync([
            new ProfileFilter("Title", "Work", ProfileComparison.StartsWith),
            new ProfileFilter("Priority", 3, ProfileComparison.AtLeast),
        ]);
        Assert.HasCount(1, matches);
        Assert.AreEqual("a", matches[0].Id);
        Assert.AreEqual(version, matches[0].Version);
        Assert.AreEqual(selected, matches[0].Value);
        Assert.HasCount(3, await notes.QueryAsync([]));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () =>
            await notes.QueryAsync([new ProfileFilter("Priority", double.NaN)]));

        await application.Database.DropTablesAsync(PluginDatabase.GetOwner(Plugin), PluginDatabase.CreateTablePrefix(Plugin));
        IPluginDatabase reinstalled = new PluginDatabase(application.Database, Plugin);
        var fresh = reinstalled.Collection("notes", Json.PluginTestNote);
        Assert.IsEmpty(await fresh.QueryAsync([]));
        Assert.IsNull(await reinstalled.Collection("archive", Json.PluginTestNote).GetAsync("a"));
        await fresh.PutAsync("a", selected, "");
        Assert.AreEqual(retained, (await theirs.GetAsync("a"))?.Version);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EmptyVersionIsOnlyForCreation(bool documents)
    {
        using var temp = new TestTempDirectory();
        await using var application = PrivateApplicationDatabase.Create(temp.Path, inMemory: documents);
        var notes = new PluginDatabase(application.Database, Plugin).Collection("notes", Json.PluginTestNote);
        Assert.ThrowsExactly<ArgumentException>(() => notes.Delete("a", ""));
        var version = await notes.PutAsync("a", new("First", 1), "");
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await notes.DeleteAsync("a", ""));
        Assert.AreEqual(version, (await notes.GetAsync("a"))?.Version);
        await notes.DeleteAsync("a", version);
        await notes.PutAsync("a", new("Recreated", 2), "");
        await Assert.ThrowsExactlyAsync<ProfileConflictException>(async () => await notes.DeleteAsync("a", version));
        Assert.AreEqual(2, (await notes.GetAsync("a"))!.Value.Priority);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task BatchesRejectChangesFromAnyOtherDatabaseInstance(bool documents)
    {
        using var temp = new TestTempDirectory();
        await using var application = PrivateApplicationDatabase.Create(temp.Path, inMemory: documents);
        IPluginDatabase db = new PluginDatabase(application.Database, Plugin);
        var notes = db.Collection("notes", Json.PluginTestNote);
        foreach (var key in new[] { "builtin:other", Plugin })
        {
            IPluginDatabase other = new PluginDatabase(application.Database, key);
            var theirs = other.Collection("notes", Json.PluginTestNote);
            await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await db.CommitAsync([
                notes.Put("own", new("Local", 1), ""),
                theirs.Put("other", new("Foreign", 2), ""),
            ]));
            Assert.IsEmpty(await notes.QueryAsync([]));
            Assert.IsEmpty(await theirs.QueryAsync([]));
        }
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task CallerOrPluginCancellationStopsReadsAndWrites(bool documents, bool stopPlugin)
    {
        using var temp = new TestTempDirectory();
        await using var application = PrivateApplicationDatabase.Create(temp.Path, inMemory: documents);
        using var lifetime = new CancellationTokenSource();
        using var caller = new CancellationTokenSource();
        IPluginDatabase db = new PluginDatabase(application.Database, Plugin, lifetime.Token);
        var notes = db.Collection("notes", Json.PluginTestNote);
        var version = await notes.PutAsync("a", new("Original", 1));
        var change = notes.Delete("a", version);
        await (stopPlugin ? lifetime : caller).CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await notes.GetAsync("a", caller.Token));
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await notes.QueryAsync([], caller.Token));
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await notes.PutAsync("a", new("Changed", 2), version, caller.Token));
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await notes.DeleteAsync("a", version, caller.Token));
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await db.CommitAsync([change], caller.Token));

        IPluginDatabase active = new PluginDatabase(application.Database, Plugin);
        Assert.AreEqual(version, (await active.Collection("notes", Json.PluginTestNote).GetAsync("a"))?.Version);
    }
}

internal sealed record PluginTestNote(string Title, int Priority);
internal sealed record PluginTestCount(int Count);

[JsonSerializable(typeof(PluginTestNote))]
[JsonSerializable(typeof(PluginTestCount))]
internal sealed partial class PluginRecordTestJsonContext : JsonSerializerContext;
