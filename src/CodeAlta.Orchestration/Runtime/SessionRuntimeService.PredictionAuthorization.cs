using CodeAlta.Catalog;

namespace CodeAlta.Orchestration.Runtime;

public sealed partial class SessionRuntimeService
{
    // Neither the provider registry version nor the original attachment captures changes to space
    // assignments or managed policy. Resolve the current session on admission and after both request gates.
    internal async ValueTask<bool> CanPredictAsync(string id, string key, CancellationToken token,
        string? predictionModel = null, string? turnModel = null)
    {
        if (_managedPolicies.Current.SendRefusal is not null || SelectionProviderOf(key) is not { IsEnabled: true }) return false;
        var session = await ResolveOwnedSessionBodyAsync(id, token, resolveAgentPrompt: false).ConfigureAwait(false);
        if (session is null || session.Status == SessionViewStatus.Archived || session.Hidden || IsNonUserDrivenSession(session)
            || !string.Equals(session.ResolvedProviderKey, key, StringComparison.OrdinalIgnoreCase)) return false;
        if (ProviderGate is { } gate && await gate(session, key, token).ConfigureAwait(false) is not null) return false;
        // A provider can require different confinement for each model, even on a raw API. Resolve
        // the attachment, temporary choice and target against the same snapshot of the sandbox scopes.
        var subject = _entries.TryGetValue(id, out var entry) && !entry.IsTerminated ? SandboxSubject.Of(entry) : SandboxSubject.Of(session);
        var scopes = await ReadSandboxScopesAsync(token).ConfigureAwait(false);
        if ((await ResolveSandboxAsync(scopes, subject, token).ConfigureAwait(false)).IsSandboxed) return false;
        if (turnModel is not null && turnModel != subject.ModelId &&
            (await ResolveSandboxAsync(scopes, subject with { ModelId = turnModel }, token).ConfigureAwait(false)).IsSandboxed) return false;
        if (predictionModel is not null && predictionModel != subject.ModelId && predictionModel != turnModel &&
            (await ResolveSandboxAsync(scopes, subject with { ModelId = predictionModel }, token).ConfigureAwait(false)).IsSandboxed) return false;
        var space = await _spaceCatalog.ResolveSessionSpaceAsync(session.SpaceId, session.ProjectRef, token).ConfigureAwait(false);
        var mode = entry is not null ? entry.PermissionMode : session.PermissionMode;
        return entry?.SideForkOpened is not > 0 && !string.Equals(ModeOrDefaults(mode, key), "plan", StringComparison.OrdinalIgnoreCase)
            && IsProviderInSpace(key, space.Id) && SelectionProviderOf(key) is { IsEnabled: true }
            && _managedPolicies.Current.SendRefusal is null;
    }
}
