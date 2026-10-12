using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;

namespace CodeAlta.Tests;

[TestClass]
public sealed class SessionViewJournalStoreTests
{
    [TestMethod]
    public async Task NativeBinding_RoundTripsThroughJournalMetadataAndYamlWithoutChangingOwnership()
    {
        using var temp = TestTempDirectory.Create();
        var options = new CatalogOptions { GlobalRoot = temp.Path };
        var journal = new SessionViewJournalStore(options);
        var now = DateTimeOffset.UtcNow;
        var binding = new AgentNativeSessionBinding
        {
            SessionId = "native-child", RootOwnerId = "original-owner", RootSessionId = "original-root-session", RootThreadId = "original-root-thread", NativeSessionId = "native-session",
            ParentSessionId = "immediate-parent-session", ParentThreadId = "immediate-parent-thread", ParentTurnId = "spawning-turn", ThreadId = "native-child-thread",
            ProviderKey = "codex-app-server", WorkingDirectory = Path.Combine(temp.Path, "child-workspace"), RootWorkingDirectory = Path.Combine(temp.Path, "root-project"),
        };
        var session = new SessionViewDescriptor
        {
            SessionId = binding.SessionId, Kind = SessionViewKind.ProjectSession, ProjectRef = "project", ProviderId = binding.ProviderKey, ProviderKey = binding.ProviderKey,
            NativeBinding = binding, ParentSessionId = binding.ParentSessionId, WorkingDirectory = binding.WorkingDirectory, Title = "Native child", CreatedAt = now, UpdatedAt = now,
        };
        await journal.EnsureHeaderAsync(session);
        var store = journal.CreateSessionStore();
        await store.UpsertSessionAsync(new() { SessionId = session.SessionId, ProviderId = new(binding.ProviderKey), ProtocolFamily = "codex-app-server", ProviderKey = binding.ProviderKey,
            NativeBinding = binding, ParentSessionId = binding.ParentSessionId, WorkingDirectory = binding.WorkingDirectory, Title = session.Title, CreatedAt = now, UpdatedAt = now });
        await store.UpsertStateAsync(new() { SessionId = session.SessionId, ProtocolFamily = "codex-app-server", ProviderKey = binding.ProviderKey, ProviderSessionId = binding.ThreadId, UpdatedAt = now });
        await journal.AppendStateAsync(session, new() { ProviderKey = binding.ProviderKey, AgentPromptId = "default" });

        var fresh = new SessionViewCatalog(options).JournalStore;
        var header = (await fresh.ListHeadersAsync()).Single();
        Assert.AreEqual(binding, header.NativeBinding);
        Assert.AreEqual(binding.WorkingDirectory, header.WorkingDirectory);
        Assert.AreEqual(binding.ParentSessionId, header.ParentSessionId);
        var metadata = (await fresh.CreateSessionStore().GetSessionAsync(binding.SessionId))!;
        Assert.AreEqual(binding, metadata.NativeBinding);
        Assert.AreEqual(binding.WorkingDirectory, metadata.WorkspacePath);
        var summary = (await fresh.CreateSessionStore().GetSessionSummaryAsync(binding.SessionId))!;
        Assert.AreEqual(binding, summary.NativeBinding);
        Assert.AreEqual(binding.ThreadId, (await fresh.CreateSessionStore().GetStateAsync(binding.SessionId))!.ProviderSessionId);
        var yaml = new SessionViewYamlSerializer();
        var markdown = yaml.SerializeSessionMarkdown(header.ToDescriptor());
        StringAssert.Contains(markdown, "native_binding:");
        var decoded = yaml.DeserializeSessionMarkdown(markdown);
        Assert.AreEqual(binding, decoded.NativeBinding);
        Assert.AreEqual(binding.RootWorkingDirectory, decoded.NativeBinding!.RootWorkingDirectory);
        Assert.AreEqual(binding.ParentSessionId, decoded.ParentSessionId);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NativeBinding_DurableProviderSelectionRejectsEvenAStaleDescriptorAndPreservesJournalBytes(bool descriptorHasBinding)
    {
        using var temp = TestTempDirectory.Create();
        var journal = new SessionViewJournalStore(new CatalogOptions { GlobalRoot = temp.Path });
        var now = DateTimeOffset.UtcNow;
        var binding = new AgentNativeSessionBinding
        {
            SessionId = "native-selection", RootOwnerId = "owner", RootSessionId = "root-session", RootThreadId = "root-thread", NativeSessionId = "native-session",
            ParentSessionId = "root-session", ParentThreadId = "root-thread", ParentTurnId = "spawning-turn", ThreadId = "child-thread", ProviderKey = "codex-app-server", WorkingDirectory = temp.Path,
        };
        var session = new SessionViewDescriptor { SessionId = binding.SessionId, Kind = SessionViewKind.GlobalSession, ProviderId = binding.ProviderKey, ProviderKey = binding.ProviderKey,
            NativeBinding = binding, WorkingDirectory = temp.Path, CreatedAt = now, UpdatedAt = now };
        await journal.EnsureHeaderAsync(session);
        var store = journal.CreateSessionStore();
        await store.UpsertSessionAsync(new() { SessionId = binding.SessionId, ProviderId = new(binding.ProviderKey), ProtocolFamily = "codex-app-server", ProviderKey = binding.ProviderKey,
            NativeBinding = binding, WorkingDirectory = temp.Path, CreatedAt = now, UpdatedAt = now });
        await store.UpsertStateAsync(new() { SessionId = binding.SessionId, ProtocolFamily = "codex-app-server", ProviderKey = binding.ProviderKey, ProviderSessionId = binding.ThreadId, UpdatedAt = now });
        var path = new AgentRuntimePathLayout(temp.Path).GetSessionFilePath(session.SessionId, now);
        var before = await File.ReadAllBytesAsync(path);
        if (!descriptorHasBinding) session.NativeBinding = null;

        await Assert.ThrowsExactlyAsync<NotSupportedException>(() => journal.SelectProviderAsync(session, binding.ProviderKey, new(new("replacement"), "Replacement", "openai-responses")));

        CollectionAssert.AreEqual(before, await File.ReadAllBytesAsync(path));
        Assert.AreEqual(binding, (await store.GetSessionSummaryAsync(binding.SessionId))!.NativeBinding);
        Assert.AreEqual(binding.ThreadId, (await store.GetStateAsync(binding.SessionId))!.ProviderSessionId);
        Assert.AreEqual(0, Directory.EnumerateFiles(temp.Path, "*.selection-*", SearchOption.AllDirectories).Count());
    }

    [TestMethod]
    public async Task ListHeadersAsync_RetriesWhenJournalIsTemporarilyLocked()
    {
        using var temp = TestTempDirectory.Create();
        var options = new CatalogOptions { GlobalRoot = temp.Path };
        var store = new SessionViewJournalStore(options);
        var createdAt = DateTimeOffset.Parse("2026-07-12T10:00:00+00:00");
        var session = new SessionViewDescriptor
        {
            SessionId = "session-sharing-violation",
            Kind = SessionViewKind.GlobalSession,
            ProviderId = ModelProviderIds.OpenAIResponses.Value,
            ProviderKey = ModelProviderIds.OpenAIResponses.Value,
            CreatedAt = createdAt,
            UpdatedAt = createdAt,
            LastActiveAt = createdAt,
        };
        await store.EnsureHeaderAsync(session).ConfigureAwait(false);
        var path = new AgentRuntimePathLayout(temp.Path).GetSessionFilePath(session.SessionId, session.CreatedAt);

        await using var exclusiveStream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, bufferSize: 4096, useAsync: true);
        var listTask = store.ListHeadersAsync();

        await Task.Delay(100).ConfigureAwait(false);
        Assert.IsFalse(listTask.IsCompleted);

        await exclusiveStream.DisposeAsync().ConfigureAwait(false);
        var headers = await listTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        Assert.AreEqual(session.SessionId, headers.Single().SessionId);
    }

    [TestMethod]
    public async Task ReadLatestStateAsync_ReadTwice_KeepsEveryValueOfTheState()
    {
        using var temp = TestTempDirectory.Create();
        var store = new SessionViewJournalStore(new CatalogOptions { GlobalRoot = temp.Path });
        var createdAt = DateTimeOffset.Parse("2026-07-12T11:00:00+00:00");
        var session = new SessionViewDescriptor
        {
            SessionId = "session-state-read-twice",
            Kind = SessionViewKind.GlobalSession,
            ProviderId = ModelProviderIds.OpenAIResponses.Value,
            ProviderKey = ModelProviderIds.OpenAIResponses.Value,
            CreatedAt = createdAt,
            UpdatedAt = createdAt,
            LastActiveAt = createdAt,
        };
        await store.AppendStateAsync(session, new SessionViewLocalState
        {
            ProviderKey = "openai",
            ModelId = "gpt-5",
            ReasoningEffort = AgentReasoningEffort.High,
            PermissionMode = "plan",
            AgentPromptId = "plan",
            Archived = true,
            MessageCount = 3,
            ParentSessionId = "session-parent",
        }).ConfigureAwait(false);

        // The first read parses the journal; the next ones answer from the state kept in memory.
        for (var read = 0; read < 3; read++)
        {
            var state = await store.ReadLatestStateAsync(session.SessionId, session.CreatedAt).ConfigureAwait(false);

            Assert.IsNotNull(state);
            Assert.AreEqual("openai", state.ProviderKey, $"read {read}");
            Assert.AreEqual("gpt-5", state.ModelId, $"read {read}");
            Assert.AreEqual(AgentReasoningEffort.High, state.ReasoningEffort, $"read {read}");
            Assert.AreEqual("plan", state.PermissionMode, $"read {read}");
            Assert.AreEqual("plan", state.AgentPromptId, $"read {read}");
            Assert.IsTrue(state.Archived, $"read {read}");
            Assert.AreEqual(3, state.MessageCount, $"read {read}");
            Assert.AreEqual("session-parent", state.ParentSessionId, $"read {read}");
        }
    }
}
