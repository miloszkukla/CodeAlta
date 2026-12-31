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

    internal bool MatchesOwner(string rootSessionId, string providerKey, CodexModelProviderRuntimeOptions options)
    {
        if (RootSessionId != rootSessionId || OwnerId != Binding.OwnerId || ProviderKey != providerKey || Command != options.Command) return false;
        if (CodexHome == options.CodexHome) return true;
        // The original native provider left an inherited profile unset. The plugin resolves
        // that profile before launch. Never treat a missing path as an arbitrary profile.
        return CodexHome is null && options.CodexHome == CodexAppServerHome.Resolve(CodexAppServerHome.NativeDefault, string.Empty, providerKey);
    }
}
