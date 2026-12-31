using CodeAlta.Agent;
using CodeAlta.Desktop.Native;
using CodeAlta.LiveTool;
using CodeAlta.Orchestration.Hosting;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Desktop.Tests;

[TestClass]
public sealed class NativeSessionsTests
{
    [TestMethod]
    public async Task DraftProvider_ListAndDefaultFollowTheProjectsSpaceAndConfiguration()
    {
        var root = Directory.CreateTempSubdirectory("alta-native-");
        try
        {
            using var timeout = new CancellationTokenSource(TestTime.Seconds(30));
            var token = timeout.Token;
            var provider = new AltaSessionSelectionTests.GatedProvider();
            await using var host = await StartAsync(root, provider, token);
            var business = new AltaSessionSelectionTests.GatedProvider("business-only", "Business only");
            host.ModelProviderRegistry.RegisterOrReplace(business.Descriptor, () => business);
            var app = new NativeSessions(host);
            var project = await app.OpenProjectAsync(root.CreateSubdirectory("work").FullName, token);
            var space = (await host.SpaceCatalog.CreateAsync("Business", cancellationToken: token)).Space!.Id;
            Assert.IsTrue((await host.SpaceCatalog.AssignAsync(project.Id, [space], [], token)).Succeeded);
            await File.WriteAllTextAsync(host.CatalogOptions.ConfigPath, $$"""
                [chat]
                default_provider = "gated"
                [providers.business-only]
                type = "codex"
                spaces = ["{{space}}"]
                """, token);
            var config = Directory.CreateDirectory(Path.Combine(project.Folder, ".alta"));
            await File.WriteAllTextAsync(Path.Combine(config.FullName, "config.toml"), "[chat]\ndefault_provider = \"business-only\"\n", token);

            var workspace = await app.LoadAsync(token);
            var chat = app.ForDraft(workspace, null);
            Assert.AreEqual("gated", chat.DefaultProviderKey);
            Assert.IsFalse(chat.Providers.Any(p => p.Key == "business-only"));
            var draft = app.ForDraft(workspace, project);
            Assert.AreEqual("business-only", draft.DefaultProviderKey);
            Assert.IsTrue(draft.Providers.Any(p => p.Key == "business-only"));
        }
        finally { root.Delete(recursive: true); }
    }

    [TestMethod]
    public async Task ProjectAndSession_ReuseTheHostAndRestoreTheSavedTimeline()
    {
        var root = Directory.CreateTempSubdirectory("alta-native-");
        try
        {
            using var timeout = new CancellationTokenSource(TestTime.Seconds(30));
            var token = timeout.Token;
            var provider = new AltaSessionSelectionTests.GatedProvider();
            await using var host = await StartAsync(root, provider, token);
            var app = new NativeSessions(host);
            var folder = root.CreateSubdirectory("other").FullName;
            var project = await app.OpenProjectAsync(folder, token);
            var reopenedProject = await app.OpenProjectAsync(folder, token);
            CollectionAssert.AreEqual(project.Spaces.ToArray(), reopenedProject.Spaces.ToArray());
            Assert.AreEqual(project, reopenedProject with { Spaces = project.Spaces });
            CollectionAssert.AreEqual(new[] { "small", "large" }, (await app.ModelsAsync("gated", token)).ToArray());
            var session = await app.CreateAsync(project.Id, "gated", token);
            Assert.AreEqual("small", session.Model);
            var file = Path.Combine(folder, "note.txt");
            await File.WriteAllTextAsync(file, "attached content", token);

            await app.SendAsync(session.Id, "Read this", "large", token, [file]);
            var finished = await UntilAsync(app, session.Id, view => !view.Busy, token);
            Assert.IsTrue(finished.Messages.Any(m => m.Role == "You" && m.Text.Contains("Read this", StringComparison.Ordinal)));
            Assert.AreEqual(1, finished.Messages.Count(m => m == new NativeMessage("Assistant", "done")));
            Assert.AreEqual("large", provider.Turns[0].Model);
            await app.RenameAsync(session.Id, "File review", token);

            var reopened = new NativeSessions(host);
            var loaded = await reopened.LoadAsync(token);
            Assert.AreEqual(1, loaded.Projects.Count(p => p.Id == project.Id));
            var restored = loaded.Sessions.Single(s => s.Id == session.Id);
            Assert.AreEqual("File review", restored.Title);
            Assert.AreEqual(project.Id, restored.ProjectId);
            var last = await UntilAsync(reopened, session.Id, _ => true, token, 1);
            Assert.IsTrue(last.HasEarlier);
            Assert.AreEqual(1, last.Messages.Count);
            var history = await UntilAsync(reopened, session.Id, _ => true, token);
            CollectionAssert.AreEqual(finished.Messages.ToArray(), history.Messages.ToArray());
            await app.ArchiveAsync(session.Id, token);
            Assert.IsFalse((await reopened.LoadAsync(token)).Sessions.Any(s => s.Id == session.Id));
        }
        finally { root.Delete(recursive: true); }
    }

    [TestMethod]
    public async Task LiveSession_ShowsAndResolvesTheExactPermissionThenStopsTheRunningTurn()
    {
        var root = Directory.CreateTempSubdirectory("alta-native-");
        try
        {
            using var timeout = new CancellationTokenSource(TestTime.Seconds(30));
            var token = timeout.Token;
            var provider = new AltaSessionSelectionTests.GatedProvider();
            await using var host = await StartAsync(root, provider, token);
            var app = new NativeSessions(host);
            var session = await app.CreateAsync(null, "gated", token);
            var release = provider.Hold();
            try
            {
                await app.SendAsync(session.Id, "Check the status", null, token);
                await WaitForTurnAsync(provider, token);
                var answer = host.RuntimeService.Permissions.RequestForSessionAsync(session.Id,
                    new AgentCommandPermissionRequest(provider.Descriptor.ProviderId, session.Id, DateTimeOffset.UtcNow, null,
                        "native-command", null, "git status\npwd\u202E", root.FullName, null, null, null, null, null), token);
                var view = await UntilAsync(app, session.Id, state => state.Request is not null, token);
                Assert.IsTrue(view.Busy);
                Assert.IsNotNull(view.Request);
                StringAssert.Contains(view.Request.Detail, $"Command{Environment.NewLine}  git status{Environment.NewLine}  pwd⟨U+202E⟩");
                await view.Request.RespondAsync("Deny", token);
                Assert.AreEqual(AgentPermissionDecisionKind.Deny, (await answer.WithinAsync(TestTime.Seconds(5), token)).Kind);
                await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => view.Request.RespondAsync("Allow once", token));
                await app.AbortAsync(session.Id, token);
                var stopped = await UntilAsync(app, session.Id, state => !state.Busy, token);
                Assert.IsNull(stopped.Request);
                Assert.IsFalse(stopped.Messages.Any(m => m.Role == "Assistant"));
            }
            finally { release.TrySetResult(); }
        }
        finally { root.Delete(recursive: true); }
    }

    [TestMethod]
    public async Task BusySession_QueuesASecondPromptWithACopyOfItsAttachment()
    {
        var root = Directory.CreateTempSubdirectory("alta-native-");
        try
        {
            using var timeout = new CancellationTokenSource(TestTime.Seconds(30));
            var token = timeout.Token;
            var provider = new AltaSessionSelectionTests.GatedProvider();
            await using var host = await StartAsync(root, provider, token);
            var app = new NativeSessions(host);
            var session = await app.CreateAsync(null, "gated", token);
            var release = provider.Hold();
            try
            {
                var path = Path.Combine(root.FullName, "follow-up.txt");
                await File.WriteAllTextAsync(path, "notes for the next turn", token);
                await app.SendAsync(session.Id, "Initial prompt", "small", token);
                await WaitForTurnAsync(provider, token);
                await app.SendAsync(session.Id, "Next prompt", "small", token, [path]);
                File.Delete(path);
                var queued = await UntilAsync(app, session.Id, view => view.QueuedCount > 0, token);
                Assert.IsTrue(queued.Busy);
            }
            finally { release.TrySetResult(); }
            var completed = await UntilAsync(app, session.Id,
                view => !view.Busy && view.Messages.Count(m => m.Role == "Assistant") == 2, token);
            Assert.AreEqual(0, completed.QueuedCount);
            Assert.IsTrue(completed.Messages.Any(m => m.Role == "You" && m.Text.Contains("follow-up.txt", StringComparison.Ordinal)));
        }
        finally { root.Delete(recursive: true); }
    }

    [TestMethod]
    public void LiveProjection_OnlyShowsTheCurrentStreamAndDropsItWhenIdle()
    {
        var history = new NativeHistory();
        var display = new RuntimeDisplaySession("session", 1, new(SessionLifecycleEventKind.RunSubmitted, "now", null),
            0, null, null, null,
            [
                new("old", "previous", AgentContentKind.Assistant, "cancelled stream", false, false, true),
                new("now", "thinking", AgentContentKind.Reasoning, "private", false, false, true),
                new("now", "partial", AgentContentKind.Assistant, "work in progress", false, false, true),
            ], false, 0, 0);

        var message = history.MessagesWithLive(display, true, null).Single();
        Assert.AreEqual(new NativeMessage("Assistant", "work in progress"), message);
        Assert.AreEqual(0, history.MessagesWithLive(display, false, null).Count);
    }

    [TestMethod]
    public void AskedChoices_KeepTheirOriginalIndexesAndRejectUnavailableAnswers()
    {
        var question = new AltaAskQuestion { AllowMultiSelect = true, Choices = [new() { Title = "A" }, new() { Title = "B" }] };
        List<string> labels = ["1. A", "2. B"];
        var answer = NativeRequests.Answer(question, 3, labels, "2, 1, 2");
        Assert.AreEqual(3, answer.QuestionIndex);
        CollectionAssert.AreEqual(new[] { 1, 0 }, answer.SelectedChoiceIndexes.ToArray());
        Assert.ThrowsExactly<ArgumentException>(() => NativeRequests.Answer(question, 3, labels, "9"));
        Assert.AreEqual("other", NativeRequests.Answer(question with { Freeform = new() }, 3, labels, "other").FreeformText);
    }

    private static Task<CodeAltaHost> StartAsync(DirectoryInfo root, AltaSessionSelectionTests.GatedProvider provider, CancellationToken token)
        => CodeAltaHost.CreateAsync(new CodeAltaHostOptions
        {
            GlobalRoot = root.CreateSubdirectory("catalog").FullName,
            CurrentProjectPath = root.CreateSubdirectory("project").FullName,
            HasInteractiveUi = true, ReadsUserHome = false, StartPlugins = false, ReviewOwnedCommandPermissions = true,
            EnableOwnedUserInput = true, EnableOwnedAsks = true,
            ConfigureModelProviders = registry => registry.RegisterOrReplace(provider.Descriptor, () => provider),
        }, token);

    private static async Task WaitForTurnAsync(AltaSessionSelectionTests.GatedProvider provider, CancellationToken token)
    {
        while (true)
        {
            lock (provider.Turns) if (provider.Turns.Count != 0) return;
            await Task.Delay(20, token);
        }
    }

    private static async Task<NativeConversation> UntilAsync(NativeSessions app, string id, Func<NativeConversation, bool> condition,
        CancellationToken token, int limit = 100)
    {
        await foreach (var view in app.WatchAsync(id, token, limit))
        {
            if (condition(view)) return view;
        }
        throw new InvalidOperationException("The session closed before the expected update.");
    }
}
