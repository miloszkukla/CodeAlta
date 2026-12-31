using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodeAlta.Agent.Runtime;
using CodeAlta.CodexAppServer;

namespace CodeAlta.Agent.Codex.Tests;

[TestClass]
public sealed class CodexLegacyRecoveryTests
{
    // Captured with the original native provider, before default tool origins were omitted.
    internal const string CallJson = """{"role":"Assistant","parts":[{"$type":"toolCall","callId":"tool1","name":"read_file","arguments":{}}]}""";
    internal const string ResultJson = """{"role":"Tool","parts":[{"$type":"toolResult","callId":"tool1","result":{"success":true,"items":[{"$type":"text","value":"done"}],"origin":"Observed"}}]}""";
    private const string UserHash = "5657C8D2AD32C7EA6E73B8F0926B92B1EA974BCD6F4E391EC41F92E708F92F08";
    private const string ObservedHash = "0BC1DB60A61D4BF6F2FD2283F81127C0C3AA8E90F97188FED0F0B06D33FE6E97";
    private const string MigratedObservedHash = "8C097DE39A5BC8835738C6A0705B6BA6CE33432FE44525C458BE551EE4960A66";

    public static IEnumerable<object[]> OriginalPrompts
    {
        get
        {
            foreach (var kind in new[] { "text", "txt", "png", "pdf", "mp3", "url" })
                foreach (var explicitHome in new[] { false, true })
                    foreach (var observed in new[] { false, true })
                        yield return [kind, explicitHome, observed];
        }
    }

    [TestMethod]
    [DataRow(null, "codex", true)]
    [DataRow(" ", "codex", true)]
    [DataRow(null, "custom-codex", false)]
    [DataRow("custom-codex", "codex", false)]
    public async Task OriginalJournal_ImplicitCliCommandMigratesOnlyToCodex(string? previous, string current, bool expected)
    {
        await using var fixture = new CodexRecoveryFixture();
        await InitializeAsync(fixture, fixture.Path, observed: false);
        var original = fixture.Context.History.OfType<AgentRawEvent>().Single(raw => raw.BackendEventType == "codex.ownerCheckpoint");
        var checkpoint = original.Raw.Deserialize(CodexRuntimeJsonContext.Default.CodexOwnerCheckpoint)! with { Command = previous };
        var entry = original with { Raw = JsonSerializer.SerializeToElement(checkpoint, CodexRuntimeJsonContext.Default.CodexOwnerCheckpoint) };
        var options = new CodexModelProviderRuntimeOptions { ProviderKey = "codex-server", Command = current, CodexHome = fixture.Path };
        Assert.AreEqual(expected, CodexOwnerCheckpoint.TryReadLatest([entry], checkpoint.OwnerId, "session", options.ProviderKey, options, child: false, out _));
    }

    [TestMethod]
    [DynamicData(nameof(OriginalPrompts))]
    public async Task OriginalJournal_ResumesAndContinuesOnItsOriginalThread(string kind, bool explicitHome, bool observed)
    {
        await using var fixture = new CodexRecoveryFixture();
        var home = explicitHome ? fixture.Path : CodexAppServerHome.Resolve(CodexAppServerHome.NativeDefault, fixture.Path, "codex-server");
        await InitializeAsync(fixture, explicitHome ? home : null, observed, kind: kind);
        await using var executor = new CodexTurnExecutor(fixture.Factory.CreateOptions(codexHome: home));
        var recovered = await executor.RecoverAsync(fixture.Context, CancellationToken.None).WithinAsync(TestTime.Seconds(5));
        Assert.AreEqual("thread-1", recovered.State.ProviderSessionId);
        var checkpoint = (await fixture.Store.ReadEventsAsync("session")).OfType<AgentRawEvent>()
            .Last(raw => raw.BackendEventType == "codex.ownerCheckpoint").Raw.Deserialize(CodexRuntimeJsonContext.Default.CodexOwnerCheckpoint)!;
        Assert.AreEqual(home, checkpoint.CodexHome);
        Assert.AreEqual(fixture.ReadBinding(recovered.State).HistoryHash, checkpoint.Binding.HistoryHash);
        if (kind == "text") Assert.AreEqual(observed ? MigratedObservedHash : UserHash, checkpoint.Binding.HistoryHash);

        var attachment = executor.AttachSession(fixture.Context with { State = recovered.State, History = recovered.History });
        var conversation = AgentSession.ReplayConversation(recovered.History, recovered.State, normalizeMissingResults: false);
        Assert.AreEqual(Digest(conversation.Select(static message => message.ToJson())), checkpoint.Binding.HistoryHash);
        conversation.Add(CodexTurnExecutorTests.User("continue"));
        var request = CodexTurnExecutorTests.Request(conversation) with { State = recovered.State, WorkingDirectory = fixture.Path };
        var response = await CodexTurnExecutorTests.ExecuteAsync(executor, request);
        Assert.AreEqual("thread-1", response.ProviderSessionId);
        Assert.AreEqual(1, fixture.Factory.Connections.Count);
        Assert.AreEqual(1, fixture.Server.Requests("thread/resume").Length);
        Assert.AreEqual(0, fixture.Server.Requests("thread/start").Length);
        var input = fixture.Server.Requests("turn/start").Single().GetProperty("params").GetProperty("input");
        Assert.AreEqual("continue", input.EnumerateArray().Single().GetProperty("text").GetString());
        await executor.DetachSessionAsync(attachment);
    }

    [TestMethod]
    public async Task OriginalBinding_CanContinueDirectlyWithoutReplayingObservedTools()
    {
        await using var fixture = new CodexRecoveryFixture();
        await InitializeAsync(fixture, null, observed: true);
        var conversation = AgentSession.ReplayConversation(fixture.Context.History, fixture.Context.State, normalizeMissingResults: false);
        conversation.Add(CodexTurnExecutorTests.User("continue"));
        var request = CodexTurnExecutorTests.Request(conversation) with { State = fixture.Context.State, WorkingDirectory = fixture.Path };
        await CodexTurnExecutorTests.ExecuteAsync(fixture.Executor, request);
        Assert.AreEqual(1, fixture.Server.Requests("thread/resume").Length);
        Assert.AreEqual(0, fixture.Server.Requests("thread/start").Length);
        var input = fixture.Server.Requests("turn/start").Single().GetProperty("params").GetProperty("input");
        Assert.AreEqual("continue", input.EnumerateArray().Single().GetProperty("text").GetString());
    }

    [TestMethod]
    public async Task OriginalJournal_MixedCheckpointsReopenOnlyOnTheMigratedProfile()
    {
        await using var fixture = new CodexRecoveryFixture();
        var home = CodexAppServerHome.Resolve(CodexAppServerHome.NativeDefault, fixture.Path, "codex-server");
        await InitializeAsync(fixture, null, observed: true);
        await using (var original = new CodexTurnExecutor(fixture.Factory.CreateOptions(codexHome: home)))
        {
            var recovered = await original.RecoverAsync(fixture.Context, CancellationToken.None).WithinAsync(TestTime.Seconds(5));
            Assert.AreEqual("thread-1", recovered.State.ProviderSessionId);
        }

        var context = fixture.Context with { State = (await fixture.Store.GetStateAsync("session"))!, History = await fixture.Store.ReadEventsAsync("session") };
        await using var unrelated = new CodexTurnExecutor(fixture.Factory.CreateOptions(codexHome: fixture.Path));
        await Assert.ThrowsExactlyAsync<IOException>(() => unrelated.RecoverAsync(context, CancellationToken.None));
        Assert.AreEqual(1, fixture.Factory.Connections.Count);
        await using var restored = new CodexTurnExecutor(fixture.Factory.CreateOptions(codexHome: home));
        var reopened = await restored.RecoverAsync(context, CancellationToken.None).WithinAsync(TestTime.Seconds(5));
        Assert.AreEqual("thread-1", reopened.State.ProviderSessionId);
        Assert.AreEqual(1, fixture.Server.Requests("thread/resume").Length);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OriginalJournal_PinnedHomeMatchesEquivalentPathsDespiteEarlierInheritedCheckpoints(bool conflictingHome)
    {
        await using var fixture = new CodexRecoveryFixture();
        await InitializeAsync(fixture, null, observed: true);
        var original = fixture.Context.History.OfType<AgentRawEvent>().Single(raw => raw.BackendEventType == "codex.ownerCheckpoint");
        var checkpoint = original.Raw.Deserialize(CodexRuntimeJsonContext.Default.CodexOwnerCheckpoint)!;
        var home = Path.Combine(fixture.Path, "profile");
        var earlier = checkpoint with { Sequence = 2, CodexHome = Path.Combine(fixture.Path, ".", conflictingHome ? "other" : "profile") };
        var pinned = checkpoint with { Sequence = 3, CodexHome = home };
        var context = fixture.Context with { History = [.. fixture.Context.History,
            original with { Raw = JsonSerializer.SerializeToElement(earlier, CodexRuntimeJsonContext.Default.CodexOwnerCheckpoint) },
            original with { Raw = JsonSerializer.SerializeToElement(pinned, CodexRuntimeJsonContext.Default.CodexOwnerCheckpoint) }] };
        await using var executor = new CodexTurnExecutor(fixture.Factory.CreateOptions(codexHome: home));
        if (conflictingHome)
        {
            await Assert.ThrowsExactlyAsync<IOException>(() => executor.RecoverAsync(context, CancellationToken.None));
            Assert.AreEqual(0, fixture.Factory.Connections.Count);
            return;
        }

        var recovered = await executor.RecoverAsync(context, CancellationToken.None).WithinAsync(TestTime.Seconds(5));
        Assert.AreEqual("thread-1", recovered.State.ProviderSessionId);
        Assert.AreEqual(1, fixture.Server.Requests("thread/resume").Length);
    }

    [TestMethod]
    public async Task OriginalJournal_AUserWrittenImageCaptionIsNotRemovedByCompatibilityReplay()
    {
        await using var fixture = new CodexRecoveryFixture();
        await InitializeAsync(fixture, null, observed: true, kind: "png");
        var input = new AgentInput([new AgentInputItem.Text("Hello"), new AgentInputItem.Text("Attached image 1: pixel.png"),
            new AgentInputItem.LocalImage(Path.Combine(fixture.Path, "pixel.png"), "pixel.png", "image/png")]);
        fixture.Context = fixture.Context with { History = [fixture.UserEvent(input), .. fixture.Context.History.Skip(1)] };
        var recovered = await fixture.RecoverAsync();
        Assert.IsNull(recovered.State.ProviderSessionId);
        Assert.IsNull(recovered.State.ProviderState);
        Assert.AreEqual(0, fixture.Factory.Connections.Count);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OriginalJournal_RejectsAnUnrelatedProfile(bool explicitHome)
    {
        await using var fixture = new CodexRecoveryFixture();
        await InitializeAsync(fixture, explicitHome ? fixture.Path : null, observed: true);
        await using var executor = new CodexTurnExecutor(fixture.Factory.CreateOptions(codexHome: Path.Combine(fixture.Path, "other")));
        await Assert.ThrowsExactlyAsync<IOException>(() => executor.RecoverAsync(fixture.Context, CancellationToken.None));
        Assert.AreEqual(0, fixture.Factory.Connections.Count);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OriginalJournal_DoesNotCollapseParentSegmentsAcrossUnixSymlinks(bool recordedLink)
    {
        if (OperatingSystem.IsWindows()) { Assert.Inconclusive("Unix resolves a symbolic link before its parent segment."); return; }
        await using var fixture = new CodexRecoveryFixture();
        var target = Directory.CreateDirectory(Path.Combine(fixture.Path, "other", "child"));
        Directory.CreateSymbolicLink(Path.Combine(fixture.Path, "link"), target.FullName);
        Directory.CreateDirectory(Path.Combine(fixture.Path, "other", "profile"));
        var direct = Directory.CreateDirectory(Path.Combine(fixture.Path, "profile")).FullName;
        var linked = Path.Combine(fixture.Path, "link", "..", "profile");
        Assert.AreEqual(direct, Path.GetFullPath(linked));
        await InitializeAsync(fixture, recordedLink ? linked : direct, observed: true);
        await using var executor = new CodexTurnExecutor(fixture.Factory.CreateOptions(codexHome: recordedLink ? direct : linked));
        await Assert.ThrowsExactlyAsync<IOException>(() => executor.RecoverAsync(fixture.Context, CancellationToken.None));
        Assert.AreEqual(0, fixture.Factory.Connections.Count);
    }

    [TestMethod]
    public async Task OriginalJournal_AnEditedToolOutcomeStillReplacesTheBinding()
    {
        await using var fixture = new CodexRecoveryFixture();
        await InitializeAsync(fixture, null, observed: true, edited: true);
        var recovered = await fixture.RecoverAsync();
        Assert.IsNull(recovered.State.ProviderSessionId);
        Assert.IsNull(recovered.State.ProviderState);
        Assert.AreEqual(0, fixture.Factory.Connections.Count);
    }

    private static string Digest(IEnumerable<string> messages)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", messages))));

    private static async Task InitializeAsync(CodexRecoveryFixture fixture, string? home, bool observed, bool edited = false, string kind = "text")
    {
        var input = AgentInput.Text("Hello");
        var digest = observed ? ObservedHash : UserHash;
        if (kind != "text")
        {
            // Construct the expected old message independently of today's input mapper.
            const string png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";
            const string url = "https://example.invalid/image?id=1";
            var file = Path.Combine(fixture.Path, kind == "png" ? "pixel.png" : "notes." + kind);
            if (kind == "png")
            {
                Directory.CreateDirectory(fixture.Path);
                await File.WriteAllBytesAsync(file, Convert.FromBase64String(png));
            }
            AgentInputItem item = kind switch
            {
                "png" => new AgentInputItem.LocalImage(file, "pixel.png", "image/png"),
                "url" => new AgentInputItem.ImageUrl(url),
                _ => new AgentInputItem.File(file),
            };
            AgentMessagePart original = kind switch
            {
                "png" => new AgentMessagePart.Data(png, "image/png", "pixel.png"),
                "url" => new AgentMessagePart.Uri(url),
                _ => new AgentMessagePart.Text($"File: {file}"),
            };
            input = new AgentInput([.. input.Items, item]);
            var message = new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("Hello"), original]).ToJson();
            digest = Digest(observed ? [message, CallJson, ResultJson] : [message]);
        }
        var binding = fixture.Binding() with { HistoryHash = digest, HistoryMessages = observed ? 3 : 1, TurnId = null };
        var history = new List<AgentEvent> { fixture.UserEvent(input) };
        if (observed)
        {
            history.Add(Raw("local.assistantMessage", CallJson));
            history.Add(Raw("local.toolMessage", edited ? ResultJson.Replace("done", "edited", StringComparison.Ordinal) : ResultJson));
        }
        var checkpoint = new CodexOwnerCheckpoint
        {
            OwnerId = binding.OwnerId, RootSessionId = "session", ProviderKey = "codex-server", Sequence = 1, Binding = binding,
            Command = Environment.ProcessPath, CodexHome = home, WorkingDirectory = fixture.Path,
        };
        history.Add(Raw("codex.ownerCheckpoint", JsonSerializer.Serialize(checkpoint, CodexRuntimeJsonContext.Default.CodexOwnerCheckpoint)));
        await fixture.InitializeAsync(binding, history);
        var state = fixture.Context.State with { ProviderState = JsonSerializer.SerializeToElement(binding, CodexRuntimeJsonContext.Default.CodexBinding) };
        await fixture.Store.UpsertStateAsync(state);
        fixture.Context = fixture.Context with { State = state, History = await fixture.Store.ReadEventsAsync("session") };

        static AgentRawEvent Raw(string type, string json) => new(new("codex-server"), "session", DateTimeOffset.UtcNow, type, JsonElement.Parse(json));
    }
}
