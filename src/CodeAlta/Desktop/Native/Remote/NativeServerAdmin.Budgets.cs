using System.Globalization;
using Avalonia.Controls;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Native;

internal sealed partial class NativeServerAdmin
{
    internal sealed record ScopeTarget(string Kind, string? Id, string Name)
    {
        public override string ToString() => Kind == "person" ? "All my work" : $"{Kind} · {Name} · {Id}";
    }

    private static ScopeTarget[] Scopes(FleetSecretTarget[] machines, FleetSecretTarget[] spaces, FleetSecretTarget[] projects) =>
    [
        new("person", null, "All my work"),
        .. machines.Select(m => new ScopeTarget("machine", m.Id, m.Name)),
        .. spaces.Select(s => new ScopeTarget("space", s.Id, s.Name)),
        .. projects.Select(p => new ScopeTarget("project", p.Id, p.Name)),
    ];

    // A project or space can have a server-side ID. Never default an unresolved scope to all work.
    internal static int BudgetTarget(ScopeTarget[] scopes, FleetBudgetView? current)
    {
        if (current is null) return 0;
        var index = Array.FindIndex(scopes, s => s.Kind == current.ScopeKind && (s.Kind == "person" || s.Id == current.ScopeId));
        if (index >= 0 || current.ScopeKind == "machine") return index;
        bool Match(ScopeTarget scope) => scope.Kind == current.ScopeKind && scope.Name == current.ScopeLabel;
        return scopes.Count(Match) == 1 ? Array.FindIndex(scopes, Match) : -1;
    }

    internal static decimal ParseLimit(string? text, string measure)
    {
        if (!decimal.TryParse(text?.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
            || value <= 0 || value > 1_000_000_000_000m || decimal.Round(value, measure == "cost" ? 6 : 0) != value)
            throw new NativeServerException("Enter a positive limit using whole tokens or US dollars with up to six decimal places.");
        return value;
    }

    private async Task<IReadOnlyList<LibraryEntry>> BudgetsAsync(CancellationToken token)
    {
        var overview = await service.BudgetsAsync(Link, token);
        Check(overview.Status);
        var rows = new List<LibraryEntry>();
        foreach (var hold in overview.Holds.Where(h => h.Status == "waiting").OrderBy(h => h.RequestedAt))
        {
            var review = $"{hold.Machine} · {hold.BudgetName}\n\n{hold.Title}\n\nRun {hold.RunId} · {hold.RequestedAt.LocalDateTime:g}";
            LibraryAction Decide(bool allow) => new(allow ? "Continue anyway…" : "Stop…", async owner =>
            {
                if (!await ReviewAsync(owner, "Run held by budget", allow ? "Exceed budget" : "Stop run", review)) return;
                var request = new FleetSecretRefRequest(epoch, Server.Id, hold.Id);
                Check((allow ? await service.ContinueRunAsync(request, owner.Token) : await service.StopRunAsync(request, owner.Token)).Status);
            });
            rows.Add(Row(hold.Title ?? hold.RunId, $"Held · {hold.BudgetName}", review, Decide(true), Decide(false)));
        }
        foreach (var notice in overview.Notifications.Where(n => !n.Read && !n.Resolved))
        {
            rows.Add(Row(notice.Subject ?? notice.Budget ?? notice.Kind, $"{notice.Severity} · {notice.CreatedAt.LocalDateTime:g}",
                $"{notice.Kind} · {notice.Machine}\n\n{notice.Problem}\n\n{notice.Detail}", new LibraryAction("Dismiss", async view =>
                Check((await service.ReadNotificationAsync(new(epoch, Server.Id, notice.Id), view.Token)).Status))));
        }
        rows.Add(Row("Spending limits", $"{overview.Budgets.Length} budgets", $"Set personal limits on cost or tokens. Periods follow {overview.TimeZone}.",
            new LibraryAction("New budget…", view => EditBudgetAsync(view, overview, null))));
        foreach (var budget in overview.Budgets)
        {
            var usage = $"{budget.Used} of {budget.Limit} {(budget.Measure == "cost" ? "USD" : "tokens")} per {budget.Period}";
            var scope = $"{budget.ScopeKind} · {budget.ScopeLabel}";
            rows.Add(Row(budget.Name, $"{budget.State} · {usage}",
                $"{scope}\n\n{usage}\n\n{budget.Mode} · {budget.Reached} when reached\n\nGranted {budget.Granted} · resets {budget.PeriodEnd?.LocalDateTime:g}",
                new LibraryAction("Edit…", view => EditBudgetAsync(view, overview, budget)),
                new LibraryAction("Remove…", async view =>
                {
                    if (await ReviewAsync(view, "Remove spending limit", "Remove", budget.Name, scope, usage))
                        Check((await service.RemoveBudgetAsync(new(epoch, Server.Id, budget.Id), view.Token)).Status);
                })));
        }
        return rows;
    }

    private async Task EditBudgetAsync(LibraryWindow view, FleetBudgetsOverview overview, FleetBudgetView? current)
    {
        var targets = Scopes(overview.Machines, overview.Spaces, overview.Projects);
        var scope = new ComboBox { ItemsSource = targets, SelectedIndex = BudgetTarget(targets, current), PlaceholderText = "Choose a scope" };
        var name = new TextBox { Text = current?.Name, MaxLength = 128 };
        var limit = new TextBox { Text = current?.Limit.ToString(CultureInfo.InvariantCulture) };
        var measure = Choices(["tokens", "cost"], current?.Measure);
        var period = Choices(["day", "week", "month"], current?.Period ?? "month");
        var mode = Choices(["advisory", "enforced"], current?.Mode);
        var reached = Choices(["hold", "stop"], current?.Reached);
        if (!await AskAsync(view, "Spending limit", "Review", Field("Name", name), Field("Scope", scope), Field("Measure", measure),
            Field("Limit in tokens or USD (decimal point)", limit), Field("Per", period), Field("Mode", mode),
            Label("Advisory limits may be exceeded before usage arrives. Enforced limits require a machine allowance."),
            Field("When reached", reached))) return;
        if (scope.SelectedItem is not ScopeTarget target) throw new NativeServerException("Choose a budget scope.");
        var request = new FleetBudgetSetRequest(epoch, Server.Id, current?.Id, Required(name), target.Kind, target.Id, Selected(measure),
            ParseLimit(limit.Text, Selected(measure)), Selected(period), Selected(mode), Selected(reached));
        if (!await ReviewAsync(view, "Sign spending limit", "Save budget", $"{request.Name} · {target}",
            $"{request.Limit} {(request.Measure == "cost" ? "USD" : "tokens")} per {request.Period} · {overview.TimeZone}",
            $"{request.Mode} · {request.Reached} new runs when reached")) return;
        Check((await service.SetBudgetAsync(request, view.Token)).Status);
    }
}
