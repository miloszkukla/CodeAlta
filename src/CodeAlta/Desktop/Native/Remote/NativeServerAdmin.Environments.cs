using Avalonia.Controls;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Fleet.Protocol;

namespace CodeAlta.Desktop.Native;

internal sealed partial class NativeServerAdmin
{
    internal static void VerifyEnvironment(FleetEnvironmentView[] latest, FleetEnvironmentView? editing, string name)
    {
        if (!FleetEnvironmentDocuments.IsName(name)) throw new NativeServerException("Use 1–64 letters, digits, hyphens or underscores for the environment name.");
        var matches = latest.Where(e => e.Name == name).ToArray();
        if (editing is null)
        {
            if (matches.Length != 0) throw new NativeServerException("This environment already exists. Edit the existing one instead.");
            return;
        }
        if (!editing.Verified || editing.Name != name || matches is not [{ Verified: true } match] ||
            match.Id != editing.Id || match.Version != editing.Version)
            throw new NativeServerException("The environment changed or could not be verified. Refresh before signing.");
    }

    private async Task<IReadOnlyList<LibraryEntry>> EnvironmentsAsync(CancellationToken token)
    {
        var overview = await service.SecretsAsync(Link, token);
        Check(overview.Status);
        var rows = new List<LibraryEntry>
        {
            Row("Run environments", $"{overview.Environments.Length} entries",
                "Define who approves runs and which machines and automations can use an environment. Add scoped values under Secrets & approvals.",
                new LibraryAction("New environment…", view => EditEnvironmentAsync(view, overview, null))),
        };
        foreach (var env in overview.Environments)
        {
            if (!env.Verified)
            {
                rows.Add(Row(env.Name, "Unverified", "This computer cannot verify the signed definition. Editing is disabled."));
                continue;
            }
            var detail = $"{env.Id}\n\nApprovers · {Display(env.ApproverNames)}\n\nSuspended · {Display(env.SuspendedApprovers)}\n\n" +
                $"Machine labels · {Display(env.Labels)}\n\nAutomation IDs · {Display(env.Automations)}";
            rows.Add(Row(env.Name, $"Verified · v{env.Version}", detail,
                new LibraryAction("Edit…", view => EditEnvironmentAsync(view, overview, env)),
                new LibraryAction("Remove…", async owner =>
                {
                    if (!await ReviewAsync(owner, "Remove environment", "Sign removal", env.Name, detail,
                        "Runs using this environment may fail.")) return;
                    await SetEnvironmentAsync(owner, env, new(epoch, Server.Id, env.Name, env.Approvers, env.Labels, env.Automations, true));
                })));
        }
        return rows;
    }

    private async Task EditEnvironmentAsync(LibraryWindow view, FleetSecretsOverview overview, FleetEnvironmentView? current)
    {
        var name = new TextBox { Text = current?.Name, MaxLength = 64, IsReadOnly = current is not null };
        static TextBox Lines(string[]? values) => new() { Text = string.Join("\n", values ?? []), AcceptsReturn = true, MinHeight = 65 };
        static string[] Values(TextBox box) => (box.Text ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries |
            StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal).ToArray();
        var labels = Lines(current?.Labels);
        var automations = Lines(current?.Automations);
        var unavailable = current?.Approvers.Except(overview.People.Select(p => p.Id)).ToArray() ?? [];
        var approvers = overview.People.Select(person => new CheckBox
        {
            Content = $"{person.Name} · {person.Id}", IsChecked = current?.Approvers.Contains(person.Id) == true,
        }).ToArray();
        if (!await AskAsync(view, "Run environment", "Review", [Field("Name", name), Field("Machine labels, one per line (any matching label)", labels),
            Field("Automation IDs, one per line", automations), Label("Any one of these people may approve a run"),
            .. approvers, Label(unavailable.Length > 0 ? $"Unavailable approvers will be removed · {Display(unavailable)}" : "")])) return;
        var chosen = overview.People.Where((_, i) => approvers[i].IsChecked == true).ToArray();
        var request = new FleetEnvironmentSetRequest(epoch, Server.Id, Required(name), chosen.Select(p => p.Id).ToArray(),
            Values(labels), Values(automations), false);
        VerifyEnvironment(overview.Environments, current, request.Name);
        if (new[] { request.Approvers.Length, request.Labels.Length, request.Automations.Length }.Max() > FleetEnvironmentDocuments.MaxListItems)
            throw new NativeServerException("Limit each list to 32 entries.");
        if (!await ReviewAsync(view, $"Sign environment · {request.Name}", "Sign and apply",
            chosen.Length == 0 ? "No approval required." : $"Approved by any one of · {Display(chosen.Select(p => $"{p.Name} · {p.Id}"))}",
            request.Labels.Length == 0 ? "Every machine is eligible." : $"Machine labels · {Display(request.Labels)}",
            request.Automations.Length == 0 ? "Every run is eligible." : $"Automation IDs · {Display(request.Automations)}",
            unavailable.Length > 0 ? $"Removing unavailable approvers · {Display(unavailable)}" : "")) return;
        await SetEnvironmentAsync(view, current, request);
    }

    private async Task SetEnvironmentAsync(LibraryWindow view, FleetEnvironmentView? current, FleetEnvironmentSetRequest request)
    {
        var fresh = await service.SecretsAsync(Link, view.Token);
        Check(fresh.Status);
        VerifyEnvironment(fresh.Environments, current, request.Name);
        if (!request.Removed && request.Approvers.Except(fresh.People.Select(p => p.Id)).Any())
            throw new NativeServerException("An approver is no longer available. Refresh before signing.");
        Check((await service.SetEnvironmentAsync(request, view.Token)).Status);
    }
}
