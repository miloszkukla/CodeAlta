using Avalonia.Controls;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Native;

internal sealed partial class NativeServerAdmin
{
    internal static string[] ListValues(string? text) => (text ?? "").Split([',', '\r', '\n'],
        StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal).ToArray();

    private static string ListText(IEnumerable<string>? values) => string.Join(", ", values ?? []);
    private static string Display(IEnumerable<string>? values) => ListText(values) is { Length: > 0 } text ? text : "None";

    private async Task<IReadOnlyList<LibraryEntry>> PoliciesAsync(CancellationToken token)
    {
        var policy = await service.PolicyAsync(Link, token);
        Check(policy.Status);
        var rows = new List<LibraryEntry>();
        if (policy.Message is not null)
            rows.Add(Row("Verification failed", "Editing disabled", "Only the last verified policy is shown. Resolve the verification problem before signing."));
        var actions = new List<LibraryAction>();
        // The shared writer normalizes empty lists to null. An empty allowlist denies all,
        // whereas null permits all. Never relax such a policy when lifting a stop or editing other fields.
        var emptyAllowlist = policy.Rules is { Providers.Count: 0 } or { Models.Count: 0 };
        if (emptyAllowlist)
            rows.Add(Row("Read-only policy", "Empty allowlist", "Editing this policy would remove its empty provider or model allowlist."));
        if (policy.CanSign && policy.Message is null && !emptyAllowlist)
        {
            actions.Add(new("Edit rules…", view => EditRulesAsync(view, policy)));
            if (policy.Stop is null) actions.Add(new("Stop work…", view => StopWorkAsync(view, policy)));
            else actions.Add(new("Lift stop…", view => SignAsync(view, policy.Rules, null)));
        }
        var stop = policy.Stop is { } held ? $"Work stopped · {held.Scope} · {ListText(held.Names)}\n\n{held.Reason}" : "No active stop.";
        rows.Add(Row($"Current policy · v{policy.Number}", policy.SignedBy ?? "No signer yet",
            $"{stop}\n\n{DescribeRules(policy.Rules)}", [.. actions]));
        rows.AddRange(policy.Versions.Select(v => Row($"Version {v.Number}", v.SignedBy ?? v.SignedAt,
            $"{v.SignedAt}\n\n{string.Join("\n\n", v.Changes)}")));
        return rows;
    }

    private static string DescribeRules(FleetPolicyRulesView? rules)
    {
        if (rules is null) return "No rules.";
        var lines = new List<string>();
        void Add(string label, object? value)
        {
            if (value is not null) lines.Add($"{label} · {value}");
        }
        if (rules.Providers is not null) Add("Providers", ListText(rules.Providers));
        if (rules.Models is not null) Add("Models", ListText(rules.Models));
        if (rules.ToolsOff is not null) Add("Tools disabled", ListText(rules.ToolsOff));
        Add("Minimum sandbox", rules.Sandbox);
        Add("Network", rules.Network);
        Add("Remote starts allowed", rules.RemoteStarts);
        Add("Agent starts allowed", rules.AgentStarts);
        Add("Maximum session minutes", rules.MaxSessionMinutes);
        Add("Maximum permissions", rules.PermissionMode);
        Add("Publish facts", rules.PublishFacts);
        Add("Require account credentials", rules.AccountCredentials);
        Add("External links allowed", rules.DeepLinks);
        return lines.Count == 0 ? "No rules." : string.Join("\n\n", lines);
    }

    internal sealed class RulesEditor
    {
        private readonly FleetPolicyRulesView? _original;
        private readonly TextBox _providers, _models, _tools, _sandbox, _minutes;
        private readonly ComboBox _network, _permission;
        private readonly CheckBox _remote, _agent, _links, _facts, _accounts;
        private const string Unlimited = "No limit";
        internal Control[] Fields { get; }

        internal RulesEditor(FleetPolicyRulesView? current)
        {
            _original = current;
            _providers = new() { Text = ListText(current?.Providers) };
            _models = new() { Text = ListText(current?.Models) };
            _tools = new() { Text = ListText(current?.ToolsOff) };
            _sandbox = new() { Text = current?.Sandbox };
            _minutes = new() { Text = current?.MaxSessionMinutes?.ToString() };
            _network = Choices([Unlimited, "off", "hosts", "on"], current?.Network ?? Unlimited);
            _permission = Choices([Unlimited, "default", "acceptEdits", "bypassPermissions"], current?.PermissionMode ?? Unlimited);
            _remote = new() { Content = "Prevent people starting remote sessions", IsChecked = current?.RemoteStarts == false };
            _agent = new() { Content = "Prevent agents starting remote work", IsChecked = current?.AgentStarts == false };
            _links = new() { Content = "Block external CodeAlta links", IsChecked = current?.DeepLinks == false };
            _facts = new() { Content = "Require session facts to be published", IsChecked = current?.PublishFacts == true };
            _accounts = new() { Content = "Require account credentials for automations", IsChecked = current?.AccountCredentials == true };
            Fields =
            [
                Label("Separate names with commas. Empty fields impose no limit."),
                Field("Allowed providers", _providers), Field("Allowed models", _models), Field("Disabled tools", _tools),
                Field("Minimum sandbox profile", _sandbox), Field("Maximum network", _network), Field("Maximum permission mode", _permission),
                Field("Maximum session minutes (1–10,080)", _minutes), _remote, _agent, _links, _facts, _accounts,
            ];
        }

        internal FleetPolicyRulesView Read()
        {
            static IReadOnlyList<string>? Names(TextBox box, IReadOnlyList<string>? previous) =>
                box.Text == ListText(previous) ? previous : ListValues(box.Text) is { Length: > 0 } list ? list : null;
            static bool? Restriction(CheckBox control, bool? previous, bool restricted) =>
                control.IsChecked == true ? restricted : previous == restricted ? null : previous;
            static string? Limit(ComboBox picker) => Selected(picker) is { } choice && choice != Unlimited ? choice : null;
            int? minutes = null;
            if (Value(_minutes) is { } value)
                minutes = int.TryParse(value, out var n) && n is > 0 and <= 10080 ? n : throw new NativeServerException("Session limit must be 1–10,080 minutes.");
            return new(Names(_providers, _original?.Providers), Names(_models, _original?.Models), Value(_sandbox),
                Names(_tools, _original?.ToolsOff), Limit(_network), Restriction(_remote, _original?.RemoteStarts, false),
                Restriction(_agent, _original?.AgentStarts, false), minutes, Limit(_permission),
                Restriction(_facts, _original?.PublishFacts, true), Restriction(_accounts, _original?.AccountCredentials, true),
                Restriction(_links, _original?.DeepLinks, false));
        }
    }

    private async Task EditRulesAsync(LibraryWindow view, FleetPolicyOverview policy)
    {
        var editor = new RulesEditor(policy.Rules);
        if (await AskAsync(view, "Edit fleet policy", "Preview", editor.Fields))
            await SignAsync(view, editor.Read(), policy.Stop);
    }

    private async Task StopWorkAsync(LibraryWindow view, FleetPolicyOverview policy)
    {
        var scope = Choices(new[] { "Select machines", "Select teams", "Entire fleet" });
        var machines = policy.Machines.Select(m => new CheckBox { Content = $"{m.Name} · {m.Id}" }).ToArray();
        var teams = policy.Teams.Select(t => new CheckBox { Content = $"{t.Name} · {t.Id}" }).ToArray();
        var reason = new TextBox { MaxLength = 512 };
        var targets = new StackPanel();
        void Refresh()
        {
            targets.Children.Clear();
            if (scope.SelectedIndex == 0) targets.Children.AddRange(machines);
            else if (scope.SelectedIndex == 1) targets.Children.AddRange(teams);
        }
        scope.SelectionChanged += (_, _) => Refresh();
        Refresh();
        if (!await AskAsync(view, "Stop work", "Preview", Field("Stop work on", scope), targets, Field("Reason", reason))) return;
        var ids = policy.Machines.Where((_, i) => machines[i].IsChecked == true).Select(m => m.Id).ToArray();
        var groupIds = policy.Teams.Where((_, i) => teams[i].IsChecked == true).Select(t => t.Id).ToArray();
        FleetPolicyStopView stop = scope.SelectedIndex switch
        {
            0 when ids.Length > 0 => new("machines", ids, [], Value(reason), []),
            1 when groupIds.Length > 0 => new("teams", [], groupIds, Value(reason), []),
            2 => new("fleet", [], [], Value(reason), []),
            _ => throw new NativeServerException("Select the machines or teams to stop."),
        };
        await SignAsync(view, policy.Rules, stop);
    }

    private async Task SignAsync(LibraryWindow view, FleetPolicyRulesView? rules, FleetPolicyStopView? stop)
    {
        var preview = await service.PreparePolicyAsync(new(epoch, Server.Id, rules, stop), view.Token);
        Check(preview.Status);
        if (preview.Changes.Count == 0) throw new NativeServerException("No policy changes.");
        if (!await ReviewAsync(view, "Review changes to the signed fleet policy", "Sign and apply", [.. preview.Changes])) return;
        Check((await service.SignPolicyAsync(new(epoch, Server.Id, rules, stop, preview.Changes), view.Token)).Status);
    }
}
