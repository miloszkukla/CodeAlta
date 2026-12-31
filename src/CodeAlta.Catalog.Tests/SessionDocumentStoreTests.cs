using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog.Bookmarks;
using CodeAlta.Core.Storage;
using CodeAlta.Testing;

namespace CodeAlta.Catalog.Tests;

[TestClass]
public sealed class SessionDocumentStoreTests
{
    private static readonly DateTimeOffset Created = new(2026, 10, 25, 9, 30, 0, TimeSpan.Zero);

    private static CatalogOptions Options() => new() { GlobalRoot = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")) };

    [TestMethod]
    public async Task WarmProjectionAndViewReadTheOtherClientsUpdatesWithoutOpeningTheJournal()
    {
        var options = Options();
        var documents = new InMemoryProfileDocuments();
        using var registered = ProfileDocuments.Register(options.GlobalRoot, documents);
        await using var database = ApplicationDatabase.Create(options);
        await using var another = ApplicationDatabase.Create(options);
        var writer = new SessionViewJournalStore(options, database);
        var session = new SessionViewDescriptor
        {
            SessionId = "shared",
            Kind = SessionViewKind.GlobalSession,
            ProviderId = "openai",
            ProviderKey = "openai",
            WorkingDirectory = Path.GetTempPath(),
            Title = "Shared",
            CreatedAt = Created,
            UpdatedAt = Created,
        };
        await writer.EnsureHeaderAsync(session);
        await writer.CreateSessionStore().UpsertSessionAsync(new AgentSessionSummary
        {
            SessionId = session.SessionId,
            ProviderId = new ModelProviderId("openai"),
            ProtocolFamily = "openai",
            ProviderKey = "openai",
            Title = "Shared",
            CreatedAt = Created,
            UpdatedAt = Created,
        });
        var reader = new SessionViewJournalStore(options, another);
        var context = new AgentSessionCacheProjectionContext(options.SessionsRoot, (_, _) =>
            throw new InvalidOperationException("The projection is current. No journal read was expected."));
        foreach (var model in new[] { "one", "two" })
        {
            await writer.AppendStateAsync(session, new SessionViewLocalState { ProviderKey = "openai", ModelId = model });
            var projection = (await reader.ProjectionCache.ListSessionsAsync(context).ToArrayAsync()).Single();
            Assert.AreEqual(model, projection.ViewState?.ModelId);
            Assert.AreEqual(model, (await reader.ReadLatestStateAsync(session.SessionId, Created))?.ModelId);
            Assert.AreEqual(session.Title, (await reader.ReadHeaderAsync(session.SessionId, Created))?.Title);
        }
        Assert.AreEqual(0, reader.JournalStateReadCount);
        Assert.HasCount(1, documents.List(Path.Combine(database.DatabasePath, "session-projections") + Path.DirectorySeparatorChar));
        Assert.HasCount(1, documents.List(Path.Combine(database.DatabasePath, "session-details") + Path.DirectorySeparatorChar));

        // Expose the same documents under another logical profile root, as on a second machine.
        var moved = Options();
        var copy = new InMemoryProfileDocuments();
        using var movedRegistration = ProfileDocuments.Register(moved.GlobalRoot, copy);
        copy.Commit([.. documents.List(options.GlobalRoot + Path.DirectorySeparatorChar)
            .Select(doc => new ProfileChange(Path.Combine(moved.GlobalRoot, Path.GetRelativePath(options.GlobalRoot, doc.Path)),
                doc.Content, ModifiedUtc: doc.ModifiedUtc))]);
        await using var movedDatabase = ApplicationDatabase.Create(moved);
        var movedReader = new SessionViewJournalStore(moved, movedDatabase);
        var movedContext = new AgentSessionCacheProjectionContext(moved.SessionsRoot, (_, _) =>
            throw new InvalidOperationException("Moving the profile should not invalidate the projection."));
        var current = (await movedReader.ProjectionCache.ListSessionsAsync(movedContext).ToArrayAsync()).Single();
        Assert.StartsWith(moved.SessionsRoot + Path.DirectorySeparatorChar, current.JournalPath);
        Assert.AreEqual("two", (await movedReader.ReadLatestStateAsync(session.SessionId, Created))?.ModelId);
        Assert.AreEqual(0, movedReader.JournalStateReadCount);
        Assert.IsFalse(Directory.Exists(options.GlobalRoot));
        Assert.IsFalse(Directory.Exists(moved.GlobalRoot));
    }

    [TestMethod]
    public async Task IndexAppendsAndReplacesIndividualTurnsAndUsageAtomically()
    {
        var options = Options();
        var documents = new InMemoryProfileDocuments();
        using var registered = ProfileDocuments.Register(options.GlobalRoot, documents);
        await using var database = ApplicationDatabase.Create(options);
        var index = new SessionJournalIndexStore(database);
        var row = new AgentSessionJournalIndexRow
        {
            SessionId = "one",
            JournalPath = Path.Combine(options.SessionsRoot, "one.jsonl"),
            Length = 100,
            LastWriteUtcTicks = Created.UtcTicks,
            EndOffset = 100,
            Guard = [1, 2],
            TurnCount = 1,
        };
        static AgentSessionJournalIndexTurn Turn(int number) => new(new AgentSessionTurn
        {
            Number = number,
            RunId = $"run-{number}",
            StartOffset = (number - 1) * 100,
            EndOffset = number * 100,
            StartedAt = Created,
        }, default, default, default);

        var stamp = new AgentSessionCacheFileStamp(Created.UtcDateTime, row.Length);
        Assert.IsTrue(await index.WriteAsync(new(row, [Turn(1)], [new(5, "run-1", Created.UtcTicks, "{}")], true, null)));
        var append = new AgentSessionJournalIndexUpdate(row with { Length = 200, EndOffset = 200, TurnCount = 2 },
            [Turn(2)], [new(105, "run-2", Created.UtcTicks, "{}")], false, stamp);
        Assert.IsTrue(await index.WriteAsync(append));
        Assert.IsFalse(await index.WriteAsync(append));
        Assert.AreEqual(2, (await index.ReadTurnsAsync("one"))?.Turns.Count);
        Assert.AreEqual(2, (await index.ReadUsageAsync("one"))?.Usage.Count);
        Assert.AreEqual(2, (await index.ReadTurnsOfRunsAsync("one", ["run-2"])).Single().Turn.Number);
        Assert.HasCount(2, documents.List(Path.Combine(database.DatabasePath, "session-turns") + Path.DirectorySeparatorChar));
        Assert.IsTrue(await index.WriteAsync(new(row, [Turn(1)], [], true, null)));
        Assert.IsEmpty((await index.ReadUsageAsync("one"))!.Usage);
        Assert.IsEmpty(await index.ReadTurnsOfRunsAsync("one", ["run-2"]));
        await index.RemoveAsync("one");
        Assert.IsNull(await index.ReadRowAsync("one"));
        Assert.IsEmpty(documents.List(database.DatabasePath + Path.DirectorySeparatorChar));
        Assert.IsFalse(Directory.Exists(options.GlobalRoot));
    }

    [TestMethod]
    public async Task BookmarksSchedulesAndExternalHeadersUseIndependentDocuments()
    {
        var options = Options();
        var documents = new InMemoryProfileDocuments();
        using var registered = ProfileDocuments.Register(options.GlobalRoot, documents);
        await using var database = ApplicationDatabase.Create(options);
        var bookmarks = new BookmarkStore(database);
        var bookmark = new Bookmark("id", BookmarkKinds.Session, "s1", "First", null, null, null, null, null, null, null, null, Created, null);
        await bookmarks.InsertAsync(bookmark, default);
        await bookmarks.InsertAsync(bookmark with { Id = "id2", SessionId = "s2" }, default);
        await bookmarks.UpdateLabelAsync("id2", "Second", default);
        await bookmarks.DeleteSessionAsync("s1", default);
        Assert.AreEqual("Second", (await bookmarks.ReadAllAsync(default)).Single().Label);

        var resumes = new SessionResumeStore(database);
        var initial = new SessionResumeRecord("s1", "original", Created, "model", 1, "from", "rate");
        Assert.IsTrue(await resumes.SaveAsync(initial));
        Assert.IsTrue(await resumes.SaveAsync(initial with { ResumeId = "replacement" }));
        Assert.IsTrue(await resumes.RemoveAsync("s1", "original"));
        Assert.AreEqual("replacement", (await resumes.ReadAllAsync()).Single().ResumeId);

        var headers = new ExternalConversationHeaderStore(database);
        var header = new AgentExternalConversationHeaderRecord("../outside.jsonl", 200, Created.UtcTicks, 1, true, "{}");
        Assert.IsTrue(await headers.WriteAsync("first", [header], []));
        Assert.IsTrue(await headers.WriteAsync("second", [header], []));
        Assert.IsTrue(await headers.WriteAsync("first", [], [header.Path]));
        Assert.IsEmpty((await headers.ReadAsync("first"))!);
        Assert.AreEqual(header, (await headers.ReadAsync("second"))!.Single());
        Assert.IsFalse(Directory.Exists(options.GlobalRoot));
    }
}
