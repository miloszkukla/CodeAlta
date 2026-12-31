using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Agent.Runtime;
using CodeAlta.Codex;

namespace CodeAlta.Agent.Codex;

internal sealed partial class CodexSession
{
    private Task<bool> HandleRequestAsync(CodexServerMessage message, CancellationToken token) => message switch
    {
        CodexServerRequest<DynamicToolCallParams, DynamicToolCallContentItems> request => RegisterOwnedBridgeAsync(request, token),
        CodexServerRequest<CommandExecutionRequestApprovalParams, CommandExecutionRequestApprovalResponse> request => CommandApprovalAsync(request, token),
        CodexServerRequest<FileChangeRequestApprovalParams, FileChangeRequestApprovalResponse> request => FileApprovalAsync(request, token),
        CodexServerRequest<PermissionsRequestApprovalParams, PermissionsRequestApprovalResponse> request => PermissionGrantAsync(request, token),
        CodexServerRequest<ToolRequestUserInputParams, ToolRequestUserInputResponse> request => QuestionAsync(request, token),
        CodexServerRequest<McpServerElicitationRequestParams, McpServerElicitationRequestResponse> request => ElicitationAsync(request, token),
        _ => Task.FromResult(false),
    };

    private bool OwnsRun(AgentProviderRunContext? run, string threadId, string? turnId)
        => run is not null && ReferenceEquals(run, _run) && !run.ExecutionToken.IsCancellationRequested &&
            _readingTurn && Owns(threadId) && turnId == _turnId;

    private async Task<bool> InteractionAsync<T, R>(CodexServerRequest<T, R> request, string threadId, string? turnId,
        Func<AgentProviderRunContext, CancellationToken, Task<R>> invoke, R canceled, CancellationToken token)
    {
        if (_attachmentRetired) { await request.ReplyAsync(canceled, token).ConfigureAwait(false); return true; }
        var run = await RequestRunAsync(threadId, turnId, token).ConfigureAwait(false);
        if (_attachmentRetired) { await request.ReplyAsync(canceled, token).ConfigureAwait(false); return true; }
        var lifetime = _interactionLifetime;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime?.Token ?? CancellationToken.None, run?.ExecutionToken ?? CancellationToken.None);
        var response = canceled;
        var acknowledged = false;
        try
        {
            if (_turnAcknowledged is { } ready) await ready.Task.WaitAsync(options.ControlTimeout, linked.Token).ConfigureAwait(false);
            acknowledged = true;
            if (OwnsRun(run, threadId, turnId)) response = await invoke(run!, linked.Token).ConfigureAwait(false);
            if (!OwnsRun(run, threadId, turnId) || linked.IsCancellationRequested) response = canceled;
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or ArgumentException or InvalidOperationException or JsonException) { response = canceled; }
        if (!acknowledged) throw new IOException("The Codex interaction binding was not acknowledged before its deadline.");
        if (linked.IsCancellationRequested) await request.ReplyAsync(canceled, token).ConfigureAwait(false);
        else await request.ReplyAsync(response, linked.Token).ConfigureAwait(false);
        return true;
    }

    private Task<bool> CommandApprovalAsync(CodexServerRequest<CommandExecutionRequestApprovalParams, CommandExecutionRequestApprovalResponse> request, CancellationToken token)
    {
        var p = request.Parameters;
        return InteractionAsync(request, p.ThreadId, p.TurnId, async (run, ct) =>
        {
            var action = p.Kind switch
            {
                CommandExecutionApprovalKind.Command => "Run a command",
                CommandExecutionApprovalKind.WriteStdin => "Send input to a running terminal",
                CommandExecutionApprovalKind.HumanCommand => "Run a user command",
                _ => null,
            };
            var cwd = p.Cwd?.Value;
            if (action is null || p.AdditionalPermissions is not null || p.NetworkApprovalContext is not null || string.IsNullOrWhiteSpace(p.Command) || string.IsNullOrWhiteSpace(cwd) ||
                p.AvailableDecisions is { } offered && !offered.Any(static value => value is CommandExecutionApprovalDecision.Accept or CommandExecutionApprovalDecision.AcceptForSession))
                return new() { Decision = new CommandExecutionApprovalDecision.Cancel() };
            if (p.EnvironmentId is { } environment) action += $" in Codex environment \"{JsonEncodedText.Encode(environment)}\"";
            var reason = string.IsNullOrWhiteSpace(p.Reason) ? action + "." : $"{action}. {p.Reason}";
            var decision = await run.OnPermissionRequest(new AgentCommandPermissionRequest(_request!.ProviderId, sessionId, DateTimeOffset.UtcNow, run.RunId,
                CallId(p.TurnId, p.ItemId) + ":approval:" + (p.ApprovalId ?? request.Id.ToString()), null, p.Command, cwd, null, reason, null, null, null) { RequiresUserDecision = true }, ct).ConfigureAwait(false);
            CommandExecutionApprovalDecision native = decision.Kind switch
            {
                AgentPermissionDecisionKind.AllowOnce => new CommandExecutionApprovalDecision.Accept(),
                AgentPermissionDecisionKind.AllowForSession => new CommandExecutionApprovalDecision.AcceptForSession(),
                AgentPermissionDecisionKind.Cancel => new CommandExecutionApprovalDecision.Cancel(),
                _ => new CommandExecutionApprovalDecision.Decline(),
            };
            if (p.AvailableDecisions is { } allowed && !allowed.Contains(native)) native = new CommandExecutionApprovalDecision.Cancel();
            return new() { Decision = native };
        }, new() { Decision = new CommandExecutionApprovalDecision.Cancel() }, token);
    }

    private Task<bool> FileApprovalAsync(CodexServerRequest<FileChangeRequestApprovalParams, FileChangeRequestApprovalResponse> request, CancellationToken token)
    {
        var p = request.Parameters;
        return InteractionAsync(request, p.ThreadId, p.TurnId, async (run, ct) =>
        {
            var decision = await run.OnPermissionRequest(new AgentFileChangePermissionRequest(_request!.ProviderId, sessionId, DateTimeOffset.UtcNow, run.RunId,
                CallId(p.TurnId, p.ItemId) + ":approval:" + request.Id, p.GrantRoot ?? _request.WorkingDirectory, p.Reason) { RequiresUserDecision = true }, ct).ConfigureAwait(false);
            return new() { Decision = decision.Kind switch
            {
                AgentPermissionDecisionKind.AllowOnce => FileChangeApprovalDecision.Accept,
                AgentPermissionDecisionKind.AllowForSession => FileChangeApprovalDecision.AcceptForSession,
                AgentPermissionDecisionKind.Cancel => FileChangeApprovalDecision.Cancel,
                _ => FileChangeApprovalDecision.Decline,
            } };
        }, new() { Decision = FileChangeApprovalDecision.Cancel }, token);
    }

    private Task<bool> PermissionGrantAsync(CodexServerRequest<PermissionsRequestApprovalParams, PermissionsRequestApprovalResponse> request, CancellationToken token)
    {
        var p = request.Parameters;
        return InteractionAsync(request, p.ThreadId, p.TurnId, async (run, ct) =>
        {
            var filesystem = p.Permissions.FileSystem;
            var read = filesystem?.Read?.Select(path => path.Value).ToArray() ?? [];
            var write = filesystem?.Write?.Select(path => path.Value).ToArray() ?? [];
            if (filesystem?.Entries is { Count: > 0 } || read.Length + write.Length > 128 || read.Concat(write).Any(static path => !Path.IsPathFullyQualified(path))) return new() { Permissions = new() };
            var decision = await run.OnPermissionRequest(new AgentAdditionalPermissionRequest(_request!.ProviderId, sessionId, DateTimeOffset.UtcNow, run.RunId,
                CallId(p.TurnId, p.ItemId) + ":permissions:" + request.Id, Array.AsReadOnly(read.ToArray()), Array.AsReadOnly(write.ToArray()), p.Permissions.Network?.Enabled == true, p.Reason) { RequiresUserDecision = true }, ct).ConfigureAwait(false);
            return decision.Kind is AgentPermissionDecisionKind.AllowOnce or AgentPermissionDecisionKind.AllowForSession
                ? new() { Permissions = new() { FileSystem = filesystem, Network = p.Permissions.Network }, Scope = decision.Kind == AgentPermissionDecisionKind.AllowForSession ? PermissionGrantScope.Session : PermissionGrantScope.Turn }
                : new() { Permissions = new() };
        }, new() { Permissions = new() }, token);
    }

    private Task<bool> QuestionAsync(CodexServerRequest<ToolRequestUserInputParams, ToolRequestUserInputResponse> request, CancellationToken token)
    {
        var p = request.Parameters;
        return InteractionAsync(request, p.ThreadId, p.TurnId, async (run, ct) =>
        {
            if (run.OnUserInputRequest is not { } ask || p.Questions.Count is 0 or > 16 || p.Questions.Select(static question => question.Id).Distinct(StringComparer.Ordinal).Count() != p.Questions.Count ||
                p.Questions.Any(static question => string.IsNullOrWhiteSpace(question.Id) || string.IsNullOrWhiteSpace(question.Question) || question.IsOther == false && question.Options is not { Count: > 0 } || question.Options is { } choices &&
                    (choices.Count > 32 || choices.Any(static choice => string.IsNullOrWhiteSpace(choice.Label)) || choices.Select(static choice => choice.Label).Distinct(StringComparer.Ordinal).Count() != choices.Count)))
                return new() { Answers = [] };
            var prompts = p.Questions.Select(static question => new AgentUserInputPrompt(question.Id, question.Question, question.Header,
                question.Options?.Select(static option => new AgentUserInputOption(option.Label, option.Description)).ToArray(), question.IsOther != false, question.IsSecret == true)).ToArray();
            var response = await AskAsync(ask, new(_request!.ProviderId, sessionId, DateTimeOffset.UtcNow, run.RunId, CallId(p.TurnId, p.ItemId) + ":question:" + request.Id, new(prompts)), ct).ConfigureAwait(false);
            var answers = new Dictionary<string, ToolRequestUserInputAnswer>(StringComparer.Ordinal);
            foreach (var prompt in prompts)
            {
                if (!response.Answers.TryGetValue(prompt.Id, out var answer) || string.IsNullOrWhiteSpace(answer) || answer.Length > 32_768 ||
                    !prompt.AllowFreeform && prompt.Options is { Count: > 0 } choices && !choices.Any(choice => choice.Label == answer)) return new() { Answers = [] };
                answers.Add(prompt.Id, new() { Answers = [answer] });
            }
            return response.Answers.Count == answers.Count ? new() { Answers = answers } : new() { Answers = [] };
        }, new() { Answers = [] }, token);
    }

    private Task<bool> ElicitationAsync(CodexServerRequest<McpServerElicitationRequestParams, McpServerElicitationRequestResponse> request, CancellationToken token)
    {
        var p = request.Parameters;
        return InteractionAsync(request, p.ThreadId, p.TurnId, async (run, ct) =>
        {
            if (p is not McpServerElicitationRequestParams.Form form || run.OnUserInputRequest is not { } ask) return new() { Action = McpServerElicitationAction.Cancel };
            var schema = JsonSerializer.SerializeToElement(form.RequestedSchema, CodexProtocolJsonContext.Default.McpElicitationSchema);
            if (!TryElicitationPrompts(schema, out var prompts)) return new() { Action = McpServerElicitationAction.Cancel };
            prompts[0] = prompts[0] with { Question = $"{p.ServerName}: {form.Message}\n\n{prompts[0].Question}" };
            var response = await AskAsync(ask, new(_request!.ProviderId, sessionId, DateTimeOffset.UtcNow, run.RunId, $"codex:{p.ThreadId}:{p.TurnId}:elicitation:{request.Id}", new(prompts)), ct).ConfigureAwait(false);
            if (!TryElicitationAnswers(schema, response, out var content)) return new() { Action = McpServerElicitationAction.Cancel };
            return new() { Action = McpServerElicitationAction.Accept, Content = content };
        }, new() { Action = McpServerElicitationAction.Cancel }, token);
    }

    private static bool TryElicitationPrompts(JsonElement schema, out AgentUserInputPrompt[] prompts)
    {
        prompts = [];
        if (!schema.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object || properties.EnumerateObject().Count() is 0 or > 16) return false;
        var required = schema.TryGetProperty("required", out var requiredValue) && requiredValue.ValueKind == JsonValueKind.Array
            ? requiredValue.EnumerateArray().Select(static value => value.GetString()!).ToArray() : [];
        if (required.Distinct(StringComparer.Ordinal).Count() != required.Length || required.Any(name => !properties.TryGetProperty(name, out _))) return false;
        var result = new List<AgentUserInputPrompt>();
        foreach (var property in properties.EnumerateObject())
        {
            var value = property.Value;
            if (string.IsNullOrWhiteSpace(property.Name) || value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("type", out var type)) return false;
            var kind = type.GetString();
            if (kind is not ("string" or "boolean" or "number" or "integer")) return false;
            foreach (var field in value.EnumerateObject())
            {
                if (field.Value.ValueKind == JsonValueKind.Null) continue;
                if (field.Name is "type" or "title" or "description" or "default") continue;
                if (kind == "string" && field.Name is "enum" or "enumNames" or "minLength" or "maxLength") continue;
                if (kind is "number" or "integer" && field.Name is "minimum" or "maximum") continue;
                return false;
            }
            if (!ValidScalarConstraints(value, kind)) return false;
            AgentUserInputOption[]? choices = null;
            if (value.TryGetProperty("enum", out var enumeration) && enumeration.ValueKind != JsonValueKind.Null)
            {
                if (enumeration.ValueKind != JsonValueKind.Array || enumeration.GetArrayLength() is 0 or > 32 || enumeration.EnumerateArray().Any(static item => item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))) return false;
                choices = enumeration.EnumerateArray().Select(static item => new AgentUserInputOption(item.GetString()!)).ToArray();
                if (choices.Select(static choice => choice.Label).Distinct(StringComparer.Ordinal).Count() != choices.Length) return false;
            }
            if (kind == "boolean") choices = [new("true"), new("false")];
            var description = value.TryGetProperty("description", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;
            var title = value.TryGetProperty("title", out var heading) && heading.ValueKind == JsonValueKind.String ? heading.GetString() : null;
            result.Add(new(property.Name, description ?? title ?? property.Name, title, choices, choices is null));
        }
        prompts = result.ToArray();
        return true;
    }

    private static bool TryElicitationAnswers(JsonElement schema, AgentUserInputResponse response, out JsonElement content)
    {
        content = default;
        var properties = schema.GetProperty("properties");
        if (response.Answers.Keys.Any(name => !properties.TryGetProperty(name, out _))) return false;
        var required = schema.TryGetProperty("required", out var requiredValue) && requiredValue.ValueKind == JsonValueKind.Array
            ? requiredValue.EnumerateArray().Select(static value => value.GetString()!).ToArray() : [];
        var result = new JsonObject();
        foreach (var property in properties.EnumerateObject())
        {
            if (!response.Answers.TryGetValue(property.Name, out var answer) || string.IsNullOrEmpty(answer))
            {
                if (required.Contains(property.Name, StringComparer.Ordinal)) return false;
                continue;
            }
            if (answer.Length > 32_768) return false;
            var value = property.Value;
            switch (value.GetProperty("type").GetString())
            {
                case "string":
                    if (value.TryGetProperty("enum", out var choices) && choices.ValueKind == JsonValueKind.Array && !choices.EnumerateArray().Any(choice => choice.GetString() == answer)) return false;
                    if (value.TryGetProperty("minLength", out var minLength) && minLength.ValueKind == JsonValueKind.Number && answer.EnumerateRunes().Count() < minLength.GetUInt32()) return false;
                    if (value.TryGetProperty("maxLength", out var maxLength) && maxLength.ValueKind == JsonValueKind.Number && answer.EnumerateRunes().Count() > maxLength.GetUInt32()) return false;
                    result[property.Name] = answer;
                    break;
                case "boolean":
                    if (answer is not ("true" or "false")) return false;
                    result[property.Name] = answer == "true";
                    break;
                case "number":
                case "integer":
                    if (!TryExactNumber(answer, out var coefficient, out var scale) ||
                        value.GetProperty("type").GetString() == "integer" && scale > 0 && coefficient % BigInteger.Pow(10, scale) != 0 ||
                        !WithinBounds(value, coefficient, scale)) return false;
                    result[property.Name] = JsonNode.Parse(answer);
                    break;
            }
        }
        content = Schema(result.ToJsonString());
        return true;
    }

    private static bool TryExactNumber(string text, out BigInteger coefficient, out int scale)
    {
        coefficient = default; scale = 0;
        text = text.Trim();
        if (text.Length is 0 or > 256) return false;
        using var document = JsonDocument.Parse(text);
        if (document.RootElement.ValueKind != JsonValueKind.Number) return false;
        var exponentAt = text.IndexOfAny(['e', 'E']);
        var exponent = 0;
        if (exponentAt >= 0 && (!int.TryParse(text.AsSpan(exponentAt + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent) || exponent is < -1024 or > 1024)) return false;
        var mantissa = exponentAt < 0 ? text : text[..exponentAt];
        var dot = mantissa.IndexOf('.');
        scale = (dot < 0 ? 0 : mantissa.Length - dot - 1) - exponent;
        return scale is >= -1024 and <= 1024 && BigInteger.TryParse(mantissa.Replace(".", "", StringComparison.Ordinal), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out coefficient);
    }

    private static int CompareNumbers(BigInteger left, int leftScale, BigInteger right, int rightScale)
    {
        var common = Math.Max(leftScale, rightScale);
        return (left * BigInteger.Pow(10, common - leftScale)).CompareTo(right * BigInteger.Pow(10, common - rightScale));
    }

    private static bool WithinBounds(JsonElement schema, BigInteger coefficient, int scale)
    {
        foreach (var name in new[] { "minimum", "maximum" })
        {
            if (!schema.TryGetProperty(name, out var bound) || bound.ValueKind == JsonValueKind.Null) continue;
            if (!TryExactNumber(bound.GetRawText(), out var boundCoefficient, out var boundScale)) return false;
            var comparison = CompareNumbers(coefficient, scale, boundCoefficient, boundScale);
            if (name == "minimum" ? comparison < 0 : comparison > 0) return false;
        }
        return true;
    }

    private static bool ValidScalarConstraints(JsonElement schema, string? kind)
    {
        if (kind == "string")
        {
            uint lower = 0, upper = uint.MaxValue;
            if (schema.TryGetProperty("minLength", out var minimum) && minimum.ValueKind != JsonValueKind.Null &&
                (minimum.ValueKind != JsonValueKind.Number || !minimum.TryGetUInt32(out lower))) return false;
            if (schema.TryGetProperty("maxLength", out var maximum) && maximum.ValueKind != JsonValueKind.Null &&
                (maximum.ValueKind != JsonValueKind.Number || !maximum.TryGetUInt32(out upper))) return false;
            return lower <= upper && lower <= 32_768;
        }
        if (kind is not ("number" or "integer")) return true;
        BigInteger lowerCoefficient = default, upperCoefficient = default;
        int lowerScale = 0, upperScale = 0;
        var hasLower = schema.TryGetProperty("minimum", out var lowerValue) && lowerValue.ValueKind != JsonValueKind.Null;
        var hasUpper = schema.TryGetProperty("maximum", out var upperValue) && upperValue.ValueKind != JsonValueKind.Null;
        if (hasLower && !TryExactNumber(lowerValue.GetRawText(), out lowerCoefficient, out lowerScale) ||
            hasUpper && !TryExactNumber(upperValue.GetRawText(), out upperCoefficient, out upperScale)) return false;
        return !hasLower || !hasUpper || CompareNumbers(lowerCoefficient, lowerScale, upperCoefficient, upperScale) <= 0;
    }
}
