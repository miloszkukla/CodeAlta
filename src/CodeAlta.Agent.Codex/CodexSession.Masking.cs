using CodeAlta.Agent.Runtime;

namespace CodeAlta.Agent.Codex;

internal sealed partial class CodexSession
{
    // Prepare the journal copy before computing its conversation hash. The native tool still
    // receives its original arguments, and neither the call identity nor the provider state changes.
    internal static AgentConversationMessage JournalMessage(AgentConversationMessage message, AgentSecretMasker? masker)
    {
        if (masker is null || masker.IsEmpty) return message;
        return message with
        {
            Parts = message.Parts.Select(part => part switch
            {
                AgentMessagePart.Text text => text with { Value = masker.MaskText(text.Value) },
                AgentMessagePart.Reasoning reasoning => reasoning with
                {
                    Value = masker.MaskText(reasoning.Value),
                    SummaryParts = reasoning.SummaryParts?.Select(item => masker.MaskText(item)).ToArray(),
                },
                AgentMessagePart.ToolCall call => call with { Arguments = masker.MaskElement(call.Arguments)!.Value },
                AgentMessagePart.ToolResult result => result with { Result = masker.MaskResult(result.Result) },
                _ => part,
            }).ToArray(),
        };
    }

    private async Task<AgentUserInputResponse> AskAsync(AgentUserInputRequestHandler ask, AgentUserInputRequest request, CancellationToken token)
    {
        if (_persistence?.SecretMasker is not { } masker) return await ask(request, token).ConfigureAwait(false);
        // An option label is also its wire value. If masking would change what the user selects,
        // decline the request instead of translating a redacted label back to a secret.
        if (request.Form.Prompts.Any(prompt => prompt.Options?.Any(option => masker.Contains(option.Label)) == true))
            return new(new Dictionary<string, string>());
        var prompts = request.Form.Prompts.Select(prompt => prompt with
        {
            Question = masker.MaskText(prompt.Question),
            Header = masker.MaskText(prompt.Header),
            Options = prompt.Options?.Select(option => option with { Description = masker.MaskText(option.Description) }).ToArray(),
        }).ToArray();
        var response = await ask(request with { Form = new(prompts) }, token).ConfigureAwait(false);
        // The answer goes only to the requesting turn. Hide subsequent echoes from output and history.
        foreach (var prompt in prompts)
            if (prompt.IsSecret && response.Answers.TryGetValue(prompt.Id, out var value) && !string.IsNullOrEmpty(value))
                masker.Retain(value);
        return response;
    }
}
