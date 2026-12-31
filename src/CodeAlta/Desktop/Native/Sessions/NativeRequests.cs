using System.Globalization;
using System.Text;
using CodeAlta.Agent;
using CodeAlta.LiveTool;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Desktop.SessionHosts;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Desktop.Native;

internal sealed record NativeRequest(string Title, string Detail, IReadOnlyList<string> Choices, bool AllowText,
    Func<string?, CancellationToken, Task> RespondAsync);

/// <summary>Shows one interaction at a time. Decisions always carry the exact runtime handle captured when shown.</summary>
internal sealed class NativeRequests(ISessionHost host, string sessionId)
{
    private object? _handle;
    private NativeRequest? _current;

    internal async Task<NativeRequest?> ReadAsync(CancellationToken token)
    {
        var commands = await host.ListPermissionsAsync(sessionId, token).ConfigureAwait(false);
        if (commands.Entries.FirstOrDefault() is { } command)
        {
            if (command.Handle.Attempt != command.Request.Handle || command.Handle.Attempt.SessionId != sessionId)
                throw new InvalidOperationException("The permission does not match the selected session.");
            return Current(command.Handle, () => Permission(command, host.ResolvePermissionAsync));
        }

        var inputs = await host.ListUserInputsAsync(sessionId, token).ConfigureAwait(false);
        if (inputs.Entries.FirstOrDefault() is { } input)
            return Current(input.Handle, () => UserInput(input, host, []));

        if (host.AsksEnabled && host.ListAsks(sessionId).Head is { State: "pending" } ask)
            return Current(ask.Handle, () => Question(ask, host, []));
        _handle = null;
        return _current = null;
    }

    private NativeRequest? Current(object handle, Func<NativeRequest> create)
    {
        if (!handle.Equals(_handle))
        {
            _current = create();
            _handle = handle;
        }
        return Volatile.Read(ref _current);
    }

    private static void Check(bool accepted)
    {
        if (!accepted) throw new InvalidOperationException("The request changed or is no longer waiting.");
    }

    private static string Lines(params IEnumerable<string?> lines)
        => string.Join(Environment.NewLine, lines.Where(line => !string.IsNullOrWhiteSpace(line)));

    // Keep multiline command text distinct from the explanation supplied by the agent.
    // A hidden direction change or control character must not alter what the review shows.
    private static string? Field(string label, string? text)
    {
        if (text is null) return null;
        var field = new StringBuilder(label).AppendLine().Append("  ");
        foreach (var ch in text)
        {
            if (ch == '\n') field.AppendLine().Append("  ");
            else if (char.GetUnicodeCategory(ch) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                field.Append($"⟨U+{(int)ch:X4}⟩");
            else field.Append(ch);
        }
        return field.ToString();
    }

    internal static NativeRequest Permission(SessionOwnedPermissionSnapshot command,
        Func<SessionOwnedPermissionHandle, AgentPermissionDecisionKind, string?, CancellationToken, ValueTask<bool>> resolve)
    {
        var item = command.Request;
        // A node may omit details it cannot represent, even without setting Shortened.
        var complete = SessionPermissionsService.HasCompleteDetails(item);
        var canAllow = complete && !item.Shortened;
        var detail = !complete ? "Details are missing or invalid. Review this request on the computer running the session."
            : Lines(item.OutsideSandbox ? "This command will run outside the sandbox." : null,
            Field("Provider", item.ProviderId.Value), Field("Working directory", item.WorkingDirectory),
            Field("Command", item.Command), Field("Allow file changes under", item.GrantRoot), Field("Reason", item.Reason),
            item.Browser is { } browser ? Lines(Field("Browser", browser.Browser), Field("Profile", browser.Profile),
                Field("Site", browser.Site ?? "No site specified")) : null,
            item.Credential is { } credential ? Lines(Field("Action", credential.Action), Field("Subject", credential.Subject),
                Field("Details", credential.Detail)) : null,
            item.Skill is { } skill ? Lines(Field("Server", skill.Server), Field("Skill", skill.Name), Field("URI", skill.Uri),
                skill.Dynamic ? "The server generates these files." : $"{skill.FileCount} files · {skill.TotalBytes:N0} bytes") : null,
            item.SessionDeletion is { } deletion ? Field($"Delete {deletion.Count} sessions", deletion.Detail) : null,
            item.Shortened ? "The host shortened the request. It cannot be approved here." : null);
        return new(complete ? $"Permission · {item.Kind}" : "Incomplete permission request", detail, canAllow ? ["Allow once", "Deny"] : ["Deny"], false,
            async (answer, token) =>
            {
                var decision = answer switch
                {
                    "Allow once" when canAllow => AgentPermissionDecisionKind.AllowOnce,
                    "Deny" => AgentPermissionDecisionKind.Deny,
                    null => AgentPermissionDecisionKind.Cancel,
                    _ => throw new InvalidOperationException("This request cannot be approved here."),
                };
                Check(await resolve(command.Handle, decision, null, token).ConfigureAwait(false));
            });
    }

    // Multiple answers belong to one form. No partial submission can reach a provider.
    private NativeRequest UserInput(SessionOwnedUserInputSnapshot input, ISessionHost service,
        IReadOnlyList<SessionOwnedUserInputAnswer> previous)
    {
        var prompt = input.Form.Prompts[previous.Count];
        var options = prompt.Options ?? [];
        NativeRequest? shown = null;
        return shown = new(prompt.Header ?? "Input requested",
            Lines([prompt.Question, .. options.Where(o => o.Description is not null).Select(o => $"{o.Label} — {o.Description}")]),
            [.. options.Select(option => option.Label)], prompt.AllowFreeform, async (answer, token) =>
            {
                if (answer is null)
                {
                    Check(await service.CancelUserInputAsync(input.Handle, token).ConfigureAwait(false));
                    return;
                }
                if (!OwnedUserInputValidation.Text(answer, 2048) || (!prompt.AllowFreeform && !options.Any(o => o.Label == answer)))
                    throw new ArgumentException("Enter a valid answer up to 2,048 characters.");
                SessionOwnedUserInputAnswer[] answers = [.. previous, new(prompt.Id, answer)];
                if (answers.Length < input.Form.Prompts.Count)
                {
                    Check(ReferenceEquals(Interlocked.CompareExchange(ref _current, UserInput(input, service, answers), shown), shown));
                    return;
                }
                Check(await service.ResolveUserInputAsync(input.Handle, answers, token).ConfigureAwait(false));
            });
    }

    private NativeRequest Question(OwnedAskHead ask, ISessionHost service, IReadOnlyList<AltaAskAnswer> previous)
    {
        var index = previous.Count;
        var questions = ask.Request.Questions;
        var question = index < questions.Count ? questions[index] : null;
        var review = ask.Request.Review;
        var labels = question?.Choices.Select((choice, i) => $"{i + 1}. {choice.Title}").ToList() ?? [];
        if (question?.IsOptional == true) labels.Add("Skip");
        var detail = question is null
            ? Lines(review?.Message, review?.Checkout, review?.Path, "Write your review to send it to the agent.")
            : Lines([question.Question, question.Description,
                .. question.Choices.Select((choice, i) => choice.Description is null ? null : $"{i + 1}. {choice.Description}"),
                question.AllowMultiSelect ? "For multiple choices, type their numbers separated by commas." : null,
                question.Freeform?.Placeholder]);
        NativeRequest? shown = null;
        return shown = new(question?.Title ?? review?.Title ?? "Review requested", detail, labels,
            question is null || question.Freeform is not null || question.AllowMultiSelect, async (answer, token) =>
            {
                if (answer is null)
                {
                    var cancelled = await service.CancelAskAsync(new(Guid.NewGuid(), ask.Handle, []), token).ConfigureAwait(false);
                    Check(cancelled.Status == "cancelled");
                    return;
                }
                var answers = previous;
                if (question is not null)
                {
                    answers = [.. previous, Answer(question, index, labels, answer)];
                    if (answers.Count < questions.Count || review is not null)
                    {
                        Check(ReferenceEquals(Interlocked.CompareExchange(ref _current, Question(ask, service, answers), shown), shown));
                        return;
                    }
                }
                var result = await service.AnswerAskAsync(new(Guid.NewGuid(), ask.Handle, answers, review is null ? null : answer), token)
                    .ConfigureAwait(false);
                Check(result.Status == "admitted");
            });
    }

    internal static AltaAskAnswer Answer(AltaAskQuestion question, int index, List<string> labels, string answer)
    {
        var result = new AltaAskAnswer { QuestionIndex = index };
        if (question.IsOptional && answer == "Skip") return result;
        var chosen = labels.IndexOf(answer);
        if (chosen >= 0) return result with { SelectedChoiceIndexes = [chosen] };
        if (question.AllowMultiSelect)
        {
            var values = answer.Split(',', StringSplitOptions.TrimEntries)
                .Select(s => int.TryParse(s, out var value) && value > 0 ? value - 1 : -1).Distinct().ToArray();
            if (values.All(i => i >= 0 && i < question.Choices.Count))
                return result with { SelectedChoiceIndexes = values };
        }
        if (question.Freeform is null || string.IsNullOrWhiteSpace(answer)) throw new ArgumentException("Choose an answer.");
        return result with { FreeformText = answer };
    }
}
