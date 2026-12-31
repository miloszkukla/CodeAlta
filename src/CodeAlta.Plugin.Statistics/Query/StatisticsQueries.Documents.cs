using System.Globalization;
using CodeAlta.Agent;
using CodeAlta.Core.Storage;
using CodeAlta.Plugin.Statistics.Facts;
using CodeAlta.Plugin.Statistics.Store;

namespace CodeAlta.Plugin.Statistics.Query;

public sealed partial class StatisticsQueries
{
    // Describe each measure once. SQLite receives its aggregate expression, while the document
    // path reads the named numeric fields directly. No query text crosses the provider boundary.
    private sealed record FactMeasure(string Sql, Func<StatisticsRow, double> Read, bool IsMaximum = false);
    private sealed record FactCondition(string Sql, Func<StatisticsRow, bool> Matches);

    private static FactMeasure SumOf(params string[] columns)
        => new("SUM(f." + string.Join(" + f.", columns) + ")", row =>
        {
            double total = 0;
            foreach (var column in columns) total += row.Real(column);
            return total;
        });

    private static FactMeasure MaximumOf(string column)
        => new($"MAX(f.{column})", row => row.Real(column), IsMaximum: true);

    private static FactCondition OneOf(string column, params int[] values)
        => new($"f.{column} IN ({string.Join(", ", values.Select(value => value.ToString(CultureInfo.InvariantCulture)))})",
            row => values.Contains((int)row.Number(column)));

    private static FactCondition ListsCondition(DetailList[] lists) => OneOf("list", [.. lists.Select(list => (int)list)]);

    private static FactCondition YourPrompts() => new("f.kind = 0 AND f.sender = 1", row => row.Number("kind") == 0 && row.Number("sender") == 1);

    private static FactCondition SampledContext() => new("f.context_samples > 0", row => row.Number("context_samples") > 0);

    private static (long First, long Last) DocumentSessionLife(StatisticsDocuments documents, IReadOnlyList<string> ids)
    {
        var sessions = DocumentSessions(documents, ids);
        return (sessions.Min(row => row["first_ms"] as long?) ?? 0, sessions.Max(row => row["last_ms"] as long?) ?? 0);
    }

    private static List<StatisticsRow> DocumentSessions(StatisticsDocuments documents, IEnumerable<string> ids)
    {
        var keys = ids.Distinct(StringComparer.Ordinal).ToArray();
        documents.Preload("session", keys.Select(id => StatisticsRow.From(["session_id"], id)));
        return [.. keys.Select(id => documents.Get("session", id)).OfType<StatisticsRow>()];
    }

    private static List<string> DocumentSessionMatches(StatisticsDocuments documents, string text)
    {
        if (documents.Get("session", text) is not null) return [text];
        // A user-supplied prefix may have a different case. An ordinal prefix query would miss those matches.
        return [.. documents.Rows("session").Select(row => row.Text("session_id"))
            .Where(id => id.StartsWith(text, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(id => id.Equals(text, StringComparison.OrdinalIgnoreCase)).Take(3)];
    }

    private static List<string> DocumentSessionTree(StatisticsDocuments documents, string root)
    {
        var children = documents.Rows("session").ToLookup(row => row.Text("parent_session_id"), row => row.Text("session_id"), StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal) { root };
        var tree = new List<string> { root };
        for (var index = 0; index < tree.Count; index++)
            foreach (var id in children[tree[index]])
                if (visited.Add(id)) tree.Add(id);
        return tree;
    }

    private static string? Project(ResolvedQuery query, StatisticsRow? session)
        => query.SessionProjects.Resolve(session?["project_ref"] as string, session?["folder_key"] as string);

    private static bool InScope(ResolvedQuery query, string sessionId, StatisticsRow? session)
    {
        if (query.SessionIds is { } ids && !ids.Contains(sessionId, StringComparer.Ordinal)) return false;
        if (query.ProjectRefs is not { } refs) return true;
        if (Project(query, session) is { } project && refs.Contains(project, StringComparer.Ordinal)) return true;
        if (!query.IncludesChats || session?.Text("project_ref").Length > 0) return false;
        if (query.ChatSpaceId is not { } space) return true;
        var recorded = session?.Text("space_id") ?? "";
        return query.OtherSpaceIds.Count > 0 ? !query.OtherSpaceIds.Contains(recorded, StringComparer.Ordinal)
            : space == "default" || recorded == space;
    }

    private static string SessionGroup(ResolvedQuery query, string group, StatisticsRow? session)
        => group switch
        {
            "space" => session?.Text("space_id") ?? "",
            "delegated" => session?["parent_session_id"] is null ? "direct" : "sub-agent",
            "creator" => session?["created_by_kind"] switch
            {
                "workflow" => "script",
                "automation" => "automation",
                "agent" => "agent",
                null or "" or "user" => session?["parent_session_id"] is null ? "you" : "agent",
                _ => "other",
            },
            _ => Project(query, session) ?? "",
        };

    private static string DocumentGroup(ResolvedQuery query, string group, StatisticsRow fact, StatisticsRow? session)
    {
        if (group is "project" or "space" or "delegated" or "creator") return SessionGroup(query, group, session);
        if (group == "script-kind")
            return fact.Text("script") switch { ScriptLabels.Inline => "inline", ScriptLabels.Unknown => "unknown", _ => "library" };
        var column = group switch
        {
            "session" => "session_id",
            "origin" => "sender",
            "content-kind" => "kind",
            "prompt-kind" => "prompt_kind",
            "agent-prompt" => "agent_prompt",
            _ => group,
        };
        return Convert.ToString(fact[column], CultureInfo.InvariantCulture) ?? "";
    }

    private static Dictionary<string, StatisticsRow?> JoinSessions(StatisticsDocuments documents, IReadOnlyList<StatisticsRow> rows)
    {
        var references = rows.DistinctBy(row => row.Text("session_id"), StringComparer.Ordinal).ToArray();
        documents.Preload("session", references);
        return references.ToDictionary(row => row.Text("session_id"), row => documents.Get("session", row.Text("session_id")), StringComparer.Ordinal);
    }

    private static bool EqualText(string value, string? filter)
        => string.IsNullOrEmpty(filter) || string.Equals(value, filter, StringComparison.OrdinalIgnoreCase);

    private static string? Effort(string? effort)
        => string.Equals(effort, "none", StringComparison.OrdinalIgnoreCase) ? "" : effort;

    private IEnumerable<(StatisticsRow Fact, StatisticsRow? Session)> DocumentFacts(
        StatisticsDocuments documents, ResolvedQuery query, DayRange range, FactTable family, bool applyOrigin, bool join)
    {
        var filter = query.Filter;
        string? FilterFor(string name, string? value)
        {
            if (string.IsNullOrEmpty(value)) return null;
            if (family.Keys.Any(key => key.Name == name)) return value;
            query.Ignored.Add(name);
            return null;
        }
        var provider = FilterFor("provider", filter.Provider);
        var model = FilterFor("model", filter.Model);
        var effort = Effort(FilterFor("effort", filter.Effort));
        var (lower, upper) = PeriodBounds(range, RollupLevel.Quarter);
        List<ProfileFilter> filters = [new("q", lower, ProfileComparison.AtLeast), new("q", upper, ProfileComparison.Less)];
        if (query.SessionIds is { Count: 1 } ids) filters.Add(new("session_id", ids[0]));
        if (filter.ToolKind is { Length: > 0 } kind)
        {
            if (family.Name == "tool" && TryParseEnum<ToolKind>(kind, out var tool)) filters.Add(new("kind", (long)tool));
            else query.Ignored.Add("toolKind");
        }
        if (filter.Origin is { Length: > 0 } origin)
        {
            if (family.Name == "content" && applyOrigin && TryParseOrigin(origin, out var sender)) filters.Add(new("sender", (long)sender));
            else if (family.Name == "script" && TryParseOrigin(origin, out var turnSender)) filters.Add(new("origin", turnSender.ToString().ToLowerInvariant()));
            else query.Ignored.Add("origin");
        }

        var rows = query.ReadRows(documents, family.TableName("", RollupLevel.Quarter), [.. filters]);
        var sessions = join || query.ProjectRefs is not null ? JoinSessions(documents, rows) : null;
        foreach (var row in rows)
        {
            var id = row.Text("session_id");
            var session = sessions?[id];
            if (InScope(query, id, session) && EqualText(row.Text("provider"), provider) && EqualText(row.Text("model"), model)
                && (effort is null || string.Equals(effort, row.Text("effort"), StringComparison.OrdinalIgnoreCase)))
                yield return (row, session);
        }
    }

    private List<AggRow> AggregateDocuments(StatisticsDocuments documents, ResolvedQuery query, BucketPlan plan,
        FactTable family, FactMeasure[] measures, string[] groups, FactCondition? condition,
        IReadOnlyList<(string Group, IReadOnlyList<string> Keys)>? restrict, bool applyOrigin)
    {
        var join = groups.Any(group => group is "project" or "space" or "creator" or "delegated");
        var merged = new Dictionary<(int Bucket, string Key), AggRow>();
        foreach (var (fact, session) in DocumentFacts(documents, query, plan.Range, family, applyOrigin, join))
        {
            if (condition is not null && !condition.Matches(fact)) continue;
            if (restrict is not null && restrict.Any(pair => !pair.Keys.Contains(DocumentGroup(query, pair.Group, fact, session), StringComparer.Ordinal))) continue;
            var bucket = plan.OfQuarter((int)fact.Number("q"));
            if (bucket < 0) continue;
            var keys = groups.Select(group => DocumentGroup(query, group, fact, session)).ToArray();
            var id = (bucket, string.Join('\u001f', keys));
            if (!merged.TryGetValue(id, out var current))
            {
                merged[id] = new(bucket, keys, [.. measures.Select(measure => measure.Read(fact))]);
                continue;
            }
            for (var index = 0; index < measures.Length; index++)
            {
                var value = measures[index].Read(fact);
                current.Values[index] = measures[index].IsMaximum ? Math.Max(current.Values[index], value) : current.Values[index] + value;
            }
        }
        return [.. merged.Values];
    }

    private List<StatisticsRow> DocumentRuns(StatisticsDocuments documents, ResolvedQuery query, DayRange range,
        bool overlapping = false, bool scripts = false)
    {
        var (lower, upper) = PeriodBounds(range, RollupLevel.Quarter);
        List<ProfileFilter> filters =
        [
            new(overlapping ? "end_ms" : "start_ms", lower * QuarterHour.Milliseconds, ProfileComparison.AtLeast),
            new("start_ms", upper * QuarterHour.Milliseconds, ProfileComparison.Less),
        ];
        if (query.SessionIds is { Count: 1 } ids) filters.Add(new("session_id", ids[0]));
        var filter = query.Filter;
        if (filter.Origin is { Length: > 0 } origin && TryParseOrigin(origin, out var sender))
            filters.Add(scripts ? new("origin", sender.ToString().ToLowerInvariant()) : new("sender", (long)sender));
        var rows = query.ReadRows(documents, scripts ? "script_run" : "run", [.. filters]);
        var sessions = query.ProjectRefs is not null ? JoinSessions(documents, rows) : null;
        var effort = Effort(filter.Effort);
        return [.. rows.Where(row => EqualText(row.Text("provider"), filter.Provider) && EqualText(row.Text("model"), filter.Model)
            && (scripts || string.IsNullOrEmpty(filter.Effort) || string.Equals(effort, row.Text("effort"), StringComparison.OrdinalIgnoreCase))
            && InScope(query, row.Text("session_id"), sessions?[row.Text("session_id")]))];
    }

    private static List<(ExtremeMeasure Measure, string Subject, long Value, string Session, string? Run, long At)> DocumentExtremes(
        StatisticsDocuments documents, ResolvedQuery query, int lower, int upper)
    {
        var rows = query.ReadRows(documents, "extreme_q", new ProfileFilter("q", lower, ProfileComparison.AtLeast), new ProfileFilter("q", upper, ProfileComparison.Less));
        var sessions = query.ProjectRefs is not null ? JoinSessions(documents, rows) : null;
        return [.. rows.Where(row => InScope(query, row.Text("session_id"), sessions?[row.Text("session_id")]))
            .OrderByDescending(row => row.Number("value")).ThenBy(row => row.Number("at_ms"))
            .Select(row => ((ExtremeMeasure)row.Number("measure"), row.Text("subject"), row.Number("value"),
                row.Text("session_id"), row["run_id"] as string, row.Number("at_ms")))];
    }

    private static SessionEntry DocumentRoot(StatisticsDocuments documents, ResolvedQuery query, string id)
    {
        var row = documents.Get("session", id) ?? throw new InvalidDataException("A statistics session no longer exists.");
        var project = Project(query, row);
        return new SessionEntry(id, row["title"] as string, project, project is null ? null : query.ProjectName(project),
            row["provider"] as string, null, row["parent_session_id"] as string, 0, 0, 0, 0, [], 0, null, row.Number("deleted") != 0);
    }

    private static List<(string Project, string Space, string Name, int Quarter, long Uses)> DocumentSkillUse(
        StatisticsDocuments documents, SessionProjects projects, int lower, int upper)
    {
        var rows = documents.Rows(FactTables.Details.TableName("", RollupLevel.Quarter),
            new ProfileFilter("q", lower, ProfileComparison.AtLeast), new ProfileFilter("q", upper, ProfileComparison.Less));
        var sessions = JoinSessions(documents, rows);
        return [.. rows.Where(row => SkillPreferenceLists.Contains((DetailList)row.Number("list")) && row.Text("name").Length > 0)
            .Select(row =>
            {
                var session = sessions[row.Text("session_id")];
                var project = projects.Resolve(session?["project_ref"] as string, session?["folder_key"] as string) ?? "";
                return (project, session?.Text("space_id") ?? "", row.Text("name"), (int)row.Number("q"), row.Number("n"));
            })];
    }

    private IEnumerable<(string Script, string Unit, double Amount)> DocumentScriptUsage(
        StatisticsDocuments documents, ResolvedQuery query, FactTable family, FactMeasure measure)
    {
        var facts = DocumentFacts(documents, query, query.Range, family, applyOrigin: false, join: true)
            .Where(pair => pair.Session?["parent_session_id"] is string && pair.Session["script_run_id"] is string).ToArray();
        var runs = facts.Select(pair => (Parent: pair.Session!.Text("parent_session_id"), Run: pair.Session.Text("script_run_id")))
            .Distinct().ToArray();
        documents.Preload("script_run", runs.Select(key => StatisticsRow.From(["session_id", "run_id"], key.Parent, key.Run)));
        var scripts = runs.ToDictionary(key => key, key => documents.Get("script_run", key.Parent, key.Run)?.Text("script"));
        foreach (var (fact, session) in facts)
            if (scripts[(session!.Text("parent_session_id"), session.Text("script_run_id"))] is { } script)
                yield return (script, fact.Text("unit"), measure.Read(fact));
    }

    private static long RunDuration(StatisticsRow row)
        => Math.Max(0, row.Number("end_ms") - row.Number("start_ms") - row.Number("skipped_ms"));

    private static RunSample Sample(StatisticsRow row)
        => new(row.Text("session_id"), row.Text("run_id"), Instant(row.Number("start_ms")), RunDuration(row),
            ((RunOutcome)row.Number("outcome")).ToString().ToLowerInvariant(), ((PromptSender)row.Number("sender")).ToString().ToLowerInvariant(),
            ((PromptKind)row.Number("prompt_kind")).ToString().ToLowerInvariant(), row.Number("prompt_chars"), row.Number("prompt_words"),
            row.Number("requests"), row.Number("tool_calls"), row.Number("tool_failures"), row.Number("input_tokens"),
            row.Number("output_tokens"), row.Number("answer_chars"), row.Number("answer_words"), row.Text("provider"), row.Text("model"), row.Text("effort"));

    private static List<GenerationRow> GenerationByModel(IReadOnlyList<StatisticsRow> runs, bool byModel, int limit)
    {
        static bool Speed(StatisticsRow row) => row.Number("generation_ticks") >= AgentGenerationSample.MinimumRateTicks
            && (row["reported_generation_tokens"] ?? row["estimated_output_tokens"]) is not null;
        return [.. runs.Where(row => row["ttft_ticks"] is not null || Speed(row))
            .GroupBy(row => (Provider: row.Text("provider"), Model: byModel ? row.Text("model") : null))
            .OrderByDescending(group => group.Count()).ThenBy(group => group.Key.Provider, StringComparer.Ordinal)
            .ThenBy(group => group.Key.Model, StringComparer.Ordinal).Take(limit).Select(group =>
            {
                var ticks = group.Sum(row => row.Number("generation_ticks"));
                var speeds = group.Where(Speed).ToList();
                var rate = ticks == 0 || speeds.Count == 0 ? (double?)null : speeds.Sum(row => row.Real("tokens_per_second") * row.Number("generation_ticks")) / ticks;
                return new GenerationRow(group.Key.Provider, group.Key.Model, rate, speeds.Any(row => row["reported_generation_tokens"] is null),
                    group.Average(row => row["ttft_ticks"] as long?) / TimeSpan.TicksPerMillisecond);
            })];
    }
}
