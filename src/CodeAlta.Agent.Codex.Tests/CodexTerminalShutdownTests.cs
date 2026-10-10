using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Agent.Runtime;

namespace CodeAlta.Agent.Codex.Tests;

[TestClass]
public sealed class CodexTerminalShutdownTests
{
    [TestMethod]
    public async Task ParentRetirement_DoesNotTerminateRetainedNativeTerminals()
    {
        var fixture = new CodexRecoveryFixture();
        var terminals = new ShutdownTerminals();
        terminals.Add("thread-1", "retained");
        try
        {
            var attachment = await StartAsync(fixture, terminals);

            await fixture.Executor.DetachSessionAsync(attachment);

            await fixture.Server.Client.AccountReadAsync(new());
            Assert.IsTrue(attachment.Owner.Leases.HasRetainedWork);
            Assert.AreEqual(0, fixture.Server.Requests("thread/backgroundTerminals/terminate").Length);
            Assert.IsTrue(terminals.Contains("thread-1", "retained"));
            terminals.ArmCleanup();
            await fixture.Executor.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { await CleanupAsync(fixture, terminals); }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ExplicitOwnerShutdown_PaginatesTerminalsAndWaitsForFreshEmptyProof(bool terminated)
    {
        var fixture = new CodexRecoveryFixture();
        var terminals = new ShutdownTerminals { Terminated = terminated, HoldEmptyProof = true };
        terminals.Add("thread-1", "first");
        terminals.Add("thread-1", "second");
        try
        {
            await StartAsync(fixture, terminals);
            terminals.ArmCleanup();

            var shutdown = fixture.Executor.ShutdownAsync();
            await terminals.EmptyProofEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.IsFalse(fixture.Server.Client.IsClosed);
            Assert.IsFalse(shutdown.IsCompleted);
            CollectionAssert.AreEquivalent(new[] { "thread-1:first", "thread-1:second" }, terminals.SuccessfulTerminations.ToArray());
            Assert.IsTrue(fixture.Server.Requests("thread/backgroundTerminals/list").Any(frame => frame.GetProperty("params").TryGetProperty("cursor", out var cursor) && cursor.GetString() == "1"));
            terminals.ReleaseEmptyProof.TrySetResult();
            await shutdown.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.IsTrue(fixture.Server.Client.IsClosed);
            await terminals.EmptyProofReplied.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsTrue(terminals.EmptyProofReplies > 0);
        }
        finally { await CleanupAsync(fixture, terminals); }
    }

    [TestMethod]
    [DataRow("initial-list")]
    [DataRow("terminate")]
    [DataRow("confirmation-list")]
    public async Task FailedNativeCleanup_RetainsConnectionAndAllowsExplicitRetry(string failure)
    {
        var fixture = new CodexRecoveryFixture();
        var terminals = new ShutdownTerminals();
        terminals.Add("thread-1", "retry-process");
        try
        {
            await StartAsync(fixture, terminals);
            terminals.ArmCleanup(failure);

            await Assert.ThrowsExactlyAsync<AgentDependencyRetentionException>(() => fixture.Executor.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5)));

            await fixture.Server.Client.AccountReadAsync(new());
            Assert.IsFalse(fixture.Server.Client.IsClosed);
            Assert.AreEqual(failure == "confirmation-list" ? 1 : 0, terminals.SuccessfulTerminations.Count);
            terminals.ArmCleanup();
            await fixture.Executor.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5));

            CollectionAssert.AreEqual(new[] { "thread-1:retry-process" }, terminals.SuccessfulTerminations.ToArray());
            await terminals.EmptyProofReplied.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsTrue(terminals.EmptyProofReplies > 0);
            Assert.IsTrue(fixture.Server.Client.IsClosed);
        }
        finally { await CleanupAsync(fixture, terminals); }
    }

    [TestMethod]
    public async Task ShutdownTargetsOwnedDescendantsByTheirOwnThreadIdsAndIgnoresForeignCensusRows()
    {
        var fixture = new CodexNativeChildFixture();
        var terminals = new ShutdownTerminals();
        try
        {
            await fixture.StartAsync();
            fixture.Server.OnRequest = terminals.HandleAsync;
            terminals.Add("thread-1", "root-process");
            terminals.Add("child", "child-process");
            terminals.Add("nested", "nested-process");
            terminals.Add("provisional", "provisional-process");
            terminals.Add("foreign", "foreign-process");
            fixture.Server.PageSize = 1;
            await fixture.AttachAsync("child", "thread-1", "turn-1", "child-turn");
            await fixture.AttachAsync("nested", "child", "child-turn", "nested-turn");
            await fixture.AnnounceAsync("provisional", "thread-1", "provisional-turn");
            await fixture.WaitForBindingAsync("provisional");
            fixture.Server.DescribeChild("foreign", "thread-1", fixture.ChildPath("foreign"), "foreign-session");
            await fixture.FinishChildAsync("nested", "nested-turn", "nested done");
            await fixture.FinishChildAsync("child", "child-turn", "child done");
            await fixture.FinishRootAsync();
            terminals.ArmCleanup();

            await fixture.Core.Executor.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(10));

            CollectionAssert.AreEquivalent(new[] { "thread-1:root-process", "child:child-process", "nested:nested-process", "provisional:provisional-process" }, terminals.SuccessfulTerminations.ToArray());
            Assert.IsTrue(terminals.Contains("foreign", "foreign-process"));
            Assert.IsFalse(fixture.Server.Requests("thread/backgroundTerminals/list").Any(frame => frame.GetProperty("params").GetProperty("threadId").GetString() == "foreign"));
            Assert.IsFalse(fixture.Prepared.Any(binding => binding.ThreadId == "provisional"));
            Assert.AreEqual(0, fixture.Executions.Count);
            fixture.AssertPassiveViews();
        }
        finally { await CleanupAsync(fixture, terminals); }
    }

    [TestMethod]
    public async Task InvalidDescendantAncestry_RetainsConnectionWithoutTerminatingUnverifiedThreads()
    {
        var fixture = new CodexRecoveryFixture();
        var terminals = new ShutdownTerminals();
        terminals.Add("thread-1", "root-process");
        terminals.Add("unverified", "foreign-process");
        try
        {
            await StartAsync(fixture, terminals);
            terminals.CensusOverride = [fixture.Server.DescribeChild("unverified", "unrelated-root", fixture.Path)];
            terminals.ArmCleanup();

            await Assert.ThrowsExactlyAsync<AgentDependencyRetentionException>(() => fixture.Executor.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5)));

            await fixture.Server.Client.AccountReadAsync(new());
            Assert.AreEqual(0, terminals.SuccessfulTerminations.Count);
            Assert.IsFalse(fixture.Server.Requests("thread/backgroundTerminals/list").Any(frame => frame.GetProperty("params").GetProperty("threadId").GetString() == "unverified"));
            terminals.CensusOverride = null;
            terminals.ArmCleanup();
            await fixture.Executor.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5));

            CollectionAssert.AreEqual(new[] { "thread-1:root-process" }, terminals.SuccessfulTerminations.ToArray());
            Assert.IsTrue(terminals.Contains("unverified", "foreign-process"));
        }
        finally { await CleanupAsync(fixture, terminals); }
    }

    private static async Task<CodexAttachment> StartAsync(CodexRecoveryFixture fixture, ShutdownTerminals terminals)
    {
        await fixture.InitializeAsync(fixture.Binding(), fixture.UserHistory());
        fixture.Factory.Configure = server => server.OnRequest = terminals.HandleAsync;
        var context = fixture.Context with { State = fixture.Context.State with { ProviderSessionId = null, ProviderState = null } };
        var attachment = (CodexAttachment)fixture.Executor.AttachSession(context);
        await CodexTurnExecutorTests.ExecuteAsync(fixture.Executor, CodexTurnExecutorTests.Request([CodexTurnExecutorTests.User("run")]) with { State = context.State, WorkingDirectory = fixture.Path });
        return attachment;
    }

    private static async Task CleanupAsync(IAsyncDisposable fixture, ShutdownTerminals terminals)
    {
        terminals.ArmCleanup();
        terminals.CensusOverride = null;
        terminals.ReleaseEmptyProof.TrySetResult();
        await fixture.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
    }

    private sealed class ShutdownTerminals
    {
        private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, JsonObject>> _processes = new(StringComparer.Ordinal);
        private int _armed;
        private int _cleaning;
        private string? _failure;
        private int _emptyProofReplies;
        internal ConcurrentQueue<string> SuccessfulTerminations { get; } = new();
        internal TaskCompletionSource EmptyProofEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource EmptyProofReplied { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseEmptyProof { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal JsonObject[]? CensusOverride { get; set; }
        internal bool Terminated { get; init; } = true;
        internal bool HoldEmptyProof { get; init; }
        internal int EmptyProofReplies => Volatile.Read(ref _emptyProofReplies);
        internal void Add(string thread, string process) => _processes.GetOrAdd(thread, static _ => new(StringComparer.Ordinal))[process] = ScriptedCodexServer.Background(process);
        internal bool Contains(string thread, string process) => _processes.TryGetValue(thread, out var processes) && processes.ContainsKey(process);
        internal void ArmCleanup(string? failure = null) { _failure = failure; Volatile.Write(ref _cleaning, 0); Volatile.Write(ref _armed, 1); }

        internal async Task<bool> HandleAsync(ScriptedCodexServer server, JsonElement frame)
        {
            var method = frame.GetProperty("method").GetString();
            if (method is not ("thread/read" or "thread/list" or "thread/backgroundTerminals/list" or "thread/backgroundTerminals/terminate")) return false;
            var parameters = frame.GetProperty("params");
            if (method == "thread/read" && parameters.GetProperty("threadId").GetString() == server.ThreadId && Volatile.Read(ref _armed) != 0)
                Volatile.Write(ref _cleaning, 1);
            if (method == "thread/list" && Volatile.Read(ref _cleaning) != 0 && CensusOverride is { } census)
            {
                await server.ReplyAsync(frame, Page(frame, census));
                return true;
            }
            if (method is not ("thread/backgroundTerminals/list" or "thread/backgroundTerminals/terminate")) return false;
            var thread = parameters.GetProperty("threadId").GetString()!;
            if (method == "thread/backgroundTerminals/terminate")
            {
                if (await FailAsync(server, frame, "terminate")) return true;
                var process = parameters.GetProperty("processId").GetString()!;
                if (_processes.TryGetValue(thread, out var processes) && processes.TryRemove(process, out _)) SuccessfulTerminations.Enqueue(thread + ":" + process);
                await server.ReplyAsync(frame, new JsonObject { ["terminated"] = Terminated });
                return true;
            }
            var items = _processes.TryGetValue(thread, out var listed) ? listed.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Value).ToArray() : [];
            if (await FailAsync(server, frame, SuccessfulTerminations.IsEmpty ? "initial-list" : "confirmation-list")) return true;
            if (Volatile.Read(ref _cleaning) != 0 && items.Length == 0)
            {
                EmptyProofEntered.TrySetResult();
                if (HoldEmptyProof) await ReleaseEmptyProof.Task;
                await server.ReplyAsync(frame, Page(frame, items));
                Interlocked.Increment(ref _emptyProofReplies);
                EmptyProofReplied.TrySetResult();
            }
            else await server.ReplyAsync(frame, Page(frame, items));
            return true;
        }

        private async Task<bool> FailAsync(ScriptedCodexServer server, JsonElement frame, string boundary)
        {
            var failure = Volatile.Read(ref _failure);
            if (Volatile.Read(ref _cleaning) == 0 || failure != boundary || Interlocked.CompareExchange(ref _failure, null, failure) != failure) return false;
            await server.ErrorAsync(frame, -32000, "Scripted native cleanup failure");
            return true;
        }

        private static JsonObject Page(JsonElement request, IReadOnlyList<JsonObject> items)
        {
            var parameters = request.GetProperty("params");
            var cursor = parameters.TryGetProperty("cursor", out var value) && value.ValueKind == JsonValueKind.String ? int.Parse(value.GetString()!, CultureInfo.InvariantCulture) : 0;
            var data = items.Skip(cursor).Take(1).Select(static item => (JsonNode)item.DeepClone()).ToArray();
            return new() { ["data"] = new JsonArray(data), ["nextCursor"] = cursor + data.Length < items.Count ? (cursor + data.Length).ToString(CultureInfo.InvariantCulture) : null };
        }
    }
}
