using Avalonia.Controls;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Native;

internal sealed partial class NativeServerAdmin
{
    private int? _before;
    private int? _next;

    private async Task<IReadOnlyList<LibraryEntry>> AuditAsync(CancellationToken token)
    {
        var result = await service.AuditAsync(new(epoch, Server.Id, null, _before, 100), token);
        Check(result.Status);
        _next = result.Before;
        return result.Items.Select(entry => Row($"#{entry.Sequence} · {entry.Action}", $"{entry.Result} · {entry.RecordedAt}",
            string.Join("\n\n", new[] { entry.PersonName, entry.PersonId, entry.DeviceName, entry.DeviceId, entry.Target, entry.Address,
                entry.RequestId, entry.Details, $"Hash · {entry.Hash}", $"Previous · {entry.PreviousHash}" }.Where(s => s is not null)))).ToArray();
    }

    private async Task VerifyAuditAsync(LibraryWindow view)
    {
        var result = await service.VerifyAuditAsync(Link, view.Token);
        Check(result.Status);
        await ReviewAsync(view, "Audit verification", "Close",
            result.Valid ? $"Verified {result.Count} records." : $"Verification failed at entry {result.BrokenAt}.", result.HeadHash ?? "");
    }

    private async Task ExportAuditAsync(LibraryWindow view)
    {
        var format = Choices(["csv", "jsonl"]);
        if (!await AskAsync(view, "Export audit log", "Choose destination", Label(Server.Url),
            Label("Export the full audit history. Save it in a private location. The server records this export."), Field("Format", format))) return;
        var result = await service.ExportAuditAsync(new(epoch, Server.Id, null, Selected(format)), view.Token);
        if (result.Status == "canceled") return;
        Check(result.Status);
        await ReviewAsync(view, "Audit exported", "Close", $"{result.Kilobytes} KB · {result.Path}");
    }

    private async Task<IReadOnlyList<LibraryEntry>> UpdatesAsync(CancellationToken token)
    {
        var result = await service.UpdatesAsync(Link, token);
        Check(result.Status);
        var updates = result.Updates ?? throw new NativeServerException("Update information is unavailable.");
        var policy = updates.Policy;
        var rows = new List<LibraryEntry>
        {
            Row($"Server · {updates.ServerVersion}", $"Update policy · {policy.Mode}",
                $"Pending · {updates.ServerPending ?? "none"}\n\n{updates.ServerLastOutcome}\n\n{policy.LastCheckAt} · {policy.LastCheckMessage}\n\n" +
                string.Join("\n\n", updates.Machines.Select(m => $"{m.Name} · {m.Version} · {(m.Online ? "online" : "offline")}")),
                new LibraryAction("Update policy…", view => UpdatePolicyAsync(view, policy)),
                new LibraryAction("Start rollout…", view => RolloutAsync(view, updates))),
        };
        foreach (var campaign in updates.Campaigns)
        {
            var detail = $"{campaign.Feed}\n\n{campaign.NotBefore} · {campaign.TimeZone}\n\nServer · {campaign.ServerState} · {campaign.ServerMessage}\n\n" +
                string.Join("\n\n", campaign.Machines.Select(m => $"{m.Name} · {m.State} · {m.Message}"));
            LibraryAction[] actions = campaign.State is "scheduled" or "updating_nodes"
                ? [new("Cancel rollout…", async owner =>
                {
                    if (await ReviewAsync(owner, "Cancel update", "Cancel rollout", $"Stop rollout #{campaign.Sequence} to {campaign.TargetVersion}?"))
                        Check((await service.CancelUpdateAsync(new(epoch, Server.Id, campaign.Id), owner.Token)).Status);
                })] : [];
            rows.Add(Row($"#{campaign.Sequence} · {campaign.TargetVersion}", campaign.State, detail, actions));
        }
        return rows;
    }

    private async Task UpdatePolicyAsync(LibraryWindow view, FleetUpdatePolicyView policy)
    {
        var mode = Choices(["manual", "pinned", "automatic"], policy.Mode);
        var version = new TextBox { Text = policy.PinnedVersion };
        var feed = new TextBox { Text = policy.Feed };
        var window = new TextBox { Text = policy.Window };
        var zone = new TextBox { Text = policy.TimeZone ?? TimeZoneInfo.Local.Id };
        if (!await AskAsync(view, "Fleet updates", "Review", Field("Mode", mode), Field("Pinned version (pinned only)", version),
            Field("Package feed (automatic only)", feed), Field("Maintenance window (HH:mm)", window), Field("Time zone", zone))) return;
        var automatic = Selected(mode) == "automatic";
        var request = new FleetUpdatePolicyRequest(epoch, Server.Id, Selected(mode), Selected(mode) == "pinned" ? Required(version) : null,
            automatic ? Value(feed) : null, automatic ? Value(window) : null, automatic ? Value(zone) : null);
        if (!await ReviewAsync(view, "Change fleet update policy", "Apply", $"{request.Mode} · {request.PinnedVersion}",
            automatic ? $"Automatic updates from {request.Feed ?? "default feed"} · {request.Window} {request.TimeZone}. Only use a trusted feed." : "")) return;
        Check((await service.SetUpdatePolicyAsync(request, view.Token)).Status);
    }

    private async Task RolloutAsync(LibraryWindow view, FleetUpdatesView updates)
    {
        var version = new TextBox { Text = updates.Policy.PinnedVersion };
        var feed = new TextBox { Text = updates.Policy.Feed };
        var rollback = new CheckBox { Content = "Allow rollback to an older version" };
        var machines = updates.Machines.Select(m => new CheckBox { Content = $"{m.Name} · {m.Id}", IsChecked = true }).ToArray();
        if (!await AskAsync(view, "Update the server and selected machines", "Review",
            [Field("Version (blank for latest stable)", version), Field("Trusted package feed (optional)", feed), rollback, .. machines])) return;
        var targets = updates.Machines.Where((_, i) => machines[i].IsChecked == true).ToArray();
        if (targets.Length == 0) throw new NativeServerException("Select at least one machine.");
        var request = new FleetUpdateStartRequest(epoch, Server.Id, Value(version), Value(feed), null, null, targets.Select(t => t.Id).ToArray(), rollback.IsChecked == true);
        if (!await ReviewAsync(view, "Sign and start update now", "Start rollout",
            $"Install {request.Version ?? "latest stable"} from {request.Feed ?? "default feed"} on the machines below and the server. Rollback allowed · {request.Rollback}",
            Display(targets.Select(t => $"{t.Name} · {t.Id}")))) return;
        Check((await service.StartUpdateAsync(request, view.Token)).Status);
    }
}
