using System.Text.Json;
using CodeAlta.Agent.Runtime;
using CodeAlta.CodexAppServer;

namespace CodeAlta.Agent.Codex;

internal sealed partial class CodexSession
{
    internal void SetAttachment(CodexAttachment attachment)
    {
        if (_attachment is not null && _attachment.Context is not null) throw new InvalidOperationException("Codex already has an active attachment.");
        if (_passiveAdvanced) throw new InvalidOperationException("The retired native transcript advanced; keep its owner passive until a fresh reconciliation.");
        if (attachment.Context is { } candidate && (candidate.Summary.SessionId != sessionId || _persistence is { } prior && prior.Provider.ProviderKey != candidate.Provider.ProviderKey))
            throw new InvalidOperationException("The attachment does not match the original Codex owner.");
        _attachment = attachment;
        _attachmentRetired = false;
        if (attachment.Context is { } context)
        {
            _persistence = context;
        }
    }

    internal async ValueTask ReleaseAttachmentAsync(CodexAttachment attachment)
    {
        if (!await _checkpointGate.WaitAsync(options.ControlTimeout).ConfigureAwait(false))
            throw new AgentDependencyRetentionException(sessionId, "attachment retirement", [new TimeoutException("A checkpoint writer did not join.")], this);
        try
        {
            if (ReferenceEquals(_attachment, attachment))
            {
                _attachment = null;
                _attachmentRetired = true;
                lock (_noticeGate)
                {
                    _pendingRunReady?.TrySetCanceled();
                    _pendingTurnAcknowledged?.TrySetCanceled();
                    _pendingProviderTurn = null;
                }
                if (_request is { } request) _request = request with { CommitProviderCheckpoint = null };
            }
            attachment.Lease.Dispose();
        }
        finally { _checkpointGate.Release(); }
    }

    private async ValueTask UpdateBindingAsync(Func<CodexBinding, CodexBinding> update, AgentTurnRequest? request, CancellationToken token)
    {
        await _checkpointGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var candidate = update(_binding ?? throw new InvalidOperationException("Codex has no native binding."));
            await PersistBindingAsync(candidate, request, token).ConfigureAwait(false);
            _binding = candidate;
        }
        finally { _checkpointGate.Release(); }
    }

    private async ValueTask PersistBindingAsync(CodexBinding binding, AgentTurnRequest? request, CancellationToken token)
    {
        if (_persistence is { } context)
        {
            var checkpoint = new CodexOwnerCheckpoint { OwnerId = OwnerId, RootSessionId = _root?.SessionId ?? sessionId, ProviderKey = context.Provider.ProviderKey,
                Sequence = _checkpointSequence + 1, WorkingDirectory = context.Summary.ExecutionDirectory, CodexHome = options.CodexHome, Command = options.Command, Binding = binding };
            await context.Store.AppendEventsAsync(context.Provider.ProtocolFamily, context.Provider.ProviderKey, sessionId,
                [new AgentRawEvent(context.ProviderId, sessionId, DateTimeOffset.UtcNow, _root is null ? "codex.ownerCheckpoint" : "codex.childCheckpoint",
                    JsonSerializer.SerializeToElement(checkpoint, CodexRuntimeJsonContext.Default.CodexOwnerCheckpoint), _run?.RunId)], token).ConfigureAwait(false);
            _checkpointSequence = checkpoint.Sequence;
        }
        if ((_attachment is not null || _root is not null) && request?.CommitProviderCheckpoint is { } commit)
            await commit(binding.ThreadId, JsonSerializer.SerializeToElement(binding, CodexRuntimeJsonContext.Default.CodexBinding), token).ConfigureAwait(false);
    }

    internal async ValueTask<AgentTurnResponse> RebaseResponseAsync(AgentTurnResponse response, IReadOnlyList<AgentConversationMessage> conversation, CancellationToken token)
    {
        await _checkpointGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var history = response.AssistantMessage.Parts.Count != 0 || !response.RequiresProviderFollowUp
                ? conversation.Concat([response.AssistantMessage]).ToArray() : conversation;
            var candidate = _binding! with { HistoryHash = HistoryHash(history), HistoryMessages = history.Count };
            return response with { ProviderState = JsonSerializer.SerializeToElement(candidate, CodexRuntimeJsonContext.Default.CodexBinding) };
        }
        finally { _checkpointGate.Release(); }
    }

    internal ValueTask CommitConversationAsync(IReadOnlyList<AgentConversationMessage> conversation, CancellationToken token)
        => UpdateBindingAsync(binding => binding with { HistoryHash = HistoryHash(conversation), HistoryMessages = conversation.Count }, _request, token);
}

internal sealed record CodexOwnerCheckpoint
{
    public required string OwnerId { get; init; }
    public required string RootSessionId { get; init; }
    public required string ProviderKey { get; init; }
    public required long Sequence { get; init; }
    public required CodexBinding Binding { get; init; }
    public string? WorkingDirectory { get; init; }
    public string? Command { get; init; }
    public string? CodexHome { get; init; }

    internal static bool TryReadLatest(IReadOnlyList<AgentEvent> history, string ownerId, string rootSessionId, string providerKey,
        CodexModelProviderRuntimeOptions options, bool child, out CodexOwnerCheckpoint? latest)
    {
        latest = null;
        var type = child ? "codex.childCheckpoint" : "codex.ownerCheckpoint";
        var pinned = false;
        foreach (var item in history)
        {
            if (item is not AgentRawEvent raw || raw.BackendEventType != type) continue;
            var checkpoint = raw.Raw.Deserialize(CodexRuntimeJsonContext.Default.CodexOwnerCheckpoint);
            if (checkpoint?.OwnerId != ownerId) continue;
            if (checkpoint.RootSessionId != rootSessionId || checkpoint.Binding.OwnerId != ownerId ||
                checkpoint.ProviderKey != providerKey) return false;
            // The old provider journaled a missing command as null, but ran "codex" on PATH.
            // Migration makes that choice explicit. Never substitute a different named executable.
            if (checkpoint.Command != options.Command &&
                !(string.IsNullOrWhiteSpace(checkpoint.Command) && options.Command == "codex")) return false;
            if (checkpoint.CodexHome is { } recorded)
            {
                if (!SameHome(recorded, options.CodexHome)) return false;
                pinned = true;
            }
            if (latest is null || latest.Sequence < checkpoint.Sequence) latest = checkpoint;
        }

        // A legacy null means the inherited profile. Once pinned, the recorded path wins
        // over changes to CODEX_HOME. A child shares its already verified root's process.
        return latest is null || pinned || child || options.CodexHome is null ||
            SameHome(CodexAppServerHome.Resolve(CodexAppServerHome.NativeDefault, string.Empty, providerKey), options.CodexHome);
    }

    private static bool SameHome(string recorded, string? configured)
    {
        if (configured is null || recorded.Contains('\0') || configured.Contains('\0') ||
            !Path.IsPathFullyQualified(recorded) || !Path.IsPathFullyQualified(configured)) return false;
        if (recorded == configured) return true;
        // Unix resolves a symbolic link before "..", while GetFullPath removes both segments lexically.
        if (!OperatingSystem.IsWindows() && (HasParentSegment(recorded) || HasParentSegment(configured))) return false;
        return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(recorded)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(configured)), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

        static bool HasParentSegment(string path) => path.Contains("/../", StringComparison.Ordinal) || path.EndsWith("/..", StringComparison.Ordinal);
    }
}
