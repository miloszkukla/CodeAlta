namespace CodeAlta.Agent.Runtime;

// A passive native turn and an AgentSession use the same bindings, including tools activated mid-turn.
internal sealed class AgentSessionToolPolicy(AgentSessionCreateOptions options, string? workingDirectory, AgentSecretMasker? secretMasker)
{
    // Every tool the session runs goes through the tool hooks and secret masker of the session, before its handler
    // returns to either the session or a harness MCP endpoint: the guards, permissions, sandbox and masking apply to
    // every direct, matched, promoted and unmatched call.
    internal IReadOnlyList<AgentToolDefinition> Prepare(IReadOnlyList<AgentToolDefinition> tools)
    {
        if (tools.Any(tool => IsDisabled(tool.Spec.Name)))
            tools = [.. tools.Where(tool => !IsDisabled(tool.Spec.Name))];
        return options.ToolInterceptor is null && secretMasker is null ? tools : [.. tools.Select(Intercept)];
    }

    internal async ValueTask<AgentRunTools> CreateRunToolsAsync(string sessionId, IReadOnlyDictionary<string, AgentToolDefinition> tools,
        bool native, CancellationToken token)
    {
        var wrap = options.CreatePluginToolWrapperAsync is { } create ? await create(sessionId, token).ConfigureAwait(false) : null;
        return new AgentRunTools(tools, wrap, IsDisabled, native ? Intercept : null);
    }

    internal AgentToolDefinition Intercept(AgentToolDefinition tool)
    {
        var intercepted = options.ToolInterceptor is { } interceptor ? interceptor.Intercept(tool, workingDirectory) : tool;
        return secretMasker is { } masker ? MaskToolHandler(intercepted, masker) : intercepted;
    }

    private static AgentToolDefinition MaskToolHandler(AgentToolDefinition tool, AgentSecretMasker masker)
        => tool with
        {
            Handler = async (invocation, cancellationToken) =>
            {
                try
                {
                    var result = await tool.Handler(invocation, cancellationToken).ConfigureAwait(false);
                    return masker.MaskResult(result);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    throw masker.MaskException(ex);
                }
            },
        };

    private bool IsDisabled(string name)
        => options.DisabledBuiltInTools?.Contains(name) == true || AgentToolPatterns.IsDisabled(name, options.DisabledToolPatterns);
}
