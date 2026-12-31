using System.Text.Json.Serialization;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Bookmarks;
using CodeAlta.Core.Storage;

namespace CodeAlta.Cli.Tests;

[TestClass]
public sealed class CliApplicationDataTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Bookmarks_RoundTripThroughSeparateCommandsAndTheProfile(bool documents)
    {
        using var root = new CliTestRoot();
        await using var backing = PrivateApplicationDatabase.Create(root.TempRoot, inMemory: true);
        using var registration = documents ? RegisterDatabase(root, backing) : null;
        var catalog = new CatalogOptions { GlobalRoot = root.Profile };
        var provider = new FakeProvider();
        var run = await root.RunAsync(provider, ["run", "--no-plugins", "--format", "jsonl", "hello"]);
        Assert.AreEqual(0, run.ExitCode, run.Stdout + run.Stderr);
        var session = CliStorageTests.SessionIdOf(run);
        Assert.IsFalse(File.Exists(catalog.ApplicationDatabasePath));
        Assert.AreNotSame(root.LastHost!.ApplicationDatabase, root.LastHost.SessionViewCatalog.JournalStore.ApplicationDatabase);

        // An open Desktop tab already has this lease. A failed command cannot change its bookmarks.
        using (var held = new SessionLeaseStore(catalog).TryAcquire(session, new SessionLeaseOwner(SessionLeaseOwner.DesktopKind, "desktop")))
        {
            Assert.IsNotNull(held);
            var busy = await root.RunAsync(provider, ["alta", "--no-plugins", "bookmark", "add", "--session", session]);
            Assert.AreNotEqual(0, busy.ExitCode);
            StringAssert.Contains(busy.Stdout, "session.inUse");
            StringAssert.Contains(busy.Stdout, "CodeAlta Desktop");
        }

        var added = await root.RunAsync(provider,
            ["alta", "--no-plugins", "bookmark", "add", "--session", session, "--label", "Follow up"]);
        Assert.AreEqual(0, added.ExitCode, added.Stdout + added.Stderr);
        StringAssert.Contains(added.Stdout, "alta.bookmark.added");
        Assert.AreEqual(!documents, File.Exists(catalog.ApplicationDatabasePath));
        if (documents)
        {
            var prefix = catalog.ApplicationDatabasePath + Path.DirectorySeparatorChar;
            var entry = backing.Database.Documents!.ListMetadata(prefix).Single();
            StringAssert.StartsWith(entry.Path, Path.Combine(prefix, "bookmarks") + Path.DirectorySeparatorChar);
        }

        // A separate application can read the command's bookmark and edit it while other hosts open.
        await using var application = ApplicationDatabase.Create(catalog);
        var view = new SessionViewJournalStore(catalog, application);
        var bookmarks = new BookmarkService(application, new SessionJournalBookmarks(view.CreateSessionStore()));
        var bookmark = (await bookmarks.ListAsync()).Single();
        Assert.AreEqual(session, bookmark.SessionId);
        Assert.AreEqual("Follow up", bookmark.Label);
        await bookmarks.RenameAsync(bookmark.Id, "Review tomorrow");

        var listed = await root.RunAsync(provider, ["alta", "--no-plugins", "bookmark", "list", "--all"]);
        Assert.AreEqual(0, listed.ExitCode, listed.Stdout + listed.Stderr);
        StringAssert.Contains(listed.Stdout, bookmark.Id);
        StringAssert.Contains(listed.Stdout, "Review tomorrow");

        // The already-open reader sees a subsequent command without a database replacement or a restart.
        var removed = await root.RunAsync(provider, ["alta", "--no-plugins", "bookmark", "remove", bookmark.Id]);
        Assert.AreEqual(0, removed.ExitCode, removed.Stdout + removed.Stderr);
        Assert.IsEmpty(await bookmarks.ListAsync());
        Assert.IsEmpty(bookmarks.BookmarkedSessionIds!);
        Assert.IsEmpty(CliTestRoot.Files(Path.Combine(root.TempRoot, PrivateApplicationDatabase.DefaultFolderName)));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task PluginDatabase_PersistsBetweenOrdinaryRunsAndStaysPrivateForTemporaryRuns(bool documents)
    {
        using var root = new CliTestRoot();
        await using var backing = PrivateApplicationDatabase.Create(root.TempRoot, inMemory: true);
        using var registration = documents ? RegisterDatabase(root, backing) : null;
        var provider = new FakeProvider();
        var counts = new List<long>();
        await RunAsync();
        await RunAsync("--isolated");
        await RunAsync("--ephemeral");
        await RunAsync("--profile", root.Profile, "--isolated");
        await RunAsync("--profile", root.Profile);

        CollectionAssert.AreEqual(new long[] { 1, 1, 1, 1, 2 }, counts);
        if (documents) Assert.IsFalse(Directory.Exists(Path.Combine(root.Profile, "data")));

        async Task RunAsync(params string[] options)
        {
            provider.Turns.Enqueue(FakeProvider.DoThenReply(async _ =>
            {
                var git = root.LastHost!.PluginRuntime.ActivePlugins.Single(plugin => plugin.Descriptor.RuntimeKey == "builtin:git");
                var visits = git.RuntimeContext.Services.Database.Collection("visits", CliVisitJsonContext.Default.CliVisitCount);
                var previous = await visits.GetAsync("runs");
                var next = new CliVisitCount((previous?.Value.Count ?? 0) + 1);
                await visits.PutAsync("runs", next, previous?.Version ?? "");
                var saved = await visits.GetAsync("runs");
                Assert.IsNotNull(saved);
                counts.Add(saved.Value.Count);
            }, "Done"));
            var run = await root.RunAsync(provider, ["run", "--offline", "--no-mcp", .. options, "hello"]);
            Assert.AreEqual(0, run.ExitCode, run.Stdout + run.Stderr);
            await Assert.ThrowsExactlyAsync<ObjectDisposedException>(async () =>
                await root.LastHost!.ApplicationDatabase.GetVersionAsync("plugin:git"));
        }
    }

    private static IDisposable RegisterDatabase(CliTestRoot root, PrivateApplicationDatabase backing)
        => ProfileDocuments.Register(root.Profile, backing.Database.Documents!,
            path => path.StartsWith("data/", StringComparison.Ordinal));
}

internal sealed record CliVisitCount(long Count);

[JsonSerializable(typeof(CliVisitCount))]
internal sealed partial class CliVisitJsonContext : JsonSerializerContext;
