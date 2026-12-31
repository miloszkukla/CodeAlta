using Avalonia.Controls;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Native;

internal sealed partial class NativeServerAdmin
{
    private static string RotationDetails(FleetAccessOnCallView? rotation) => rotation is null
        ? "No rotation. Requests for the on-call person go to the whole team."
        : $"On call · {rotation.OnCallNow ?? "unassigned"} until {rotation.Until?.LocalDateTime.ToString("g") ?? "unknown"}" +
          $"\n\n{rotation.ShiftHours} hours per shift · {string.Join(" → ", rotation.People)}";

    private void AddTeamActions(List<LibraryAction> edits, FleetAccessOverview access, FleetAccessTeamView team)
    {
        if (!team.CanManage) return;
        edits.Add(new("Team settings…", async owner =>
        {
            var name = new TextBox { Text = team.Name, MaxLength = 64 };
            var allow = new CheckBox { Content = "Run members’ automations on team machines", IsChecked = team.RunsMemberAutomations };
            if (!await AskAsync(owner, "Team settings", "Review", Field("Team name", name), allow)) return;
            var rename = Required(name);
            var run = allow.IsChecked == true;
            if (rename == team.Name && run == team.RunsMemberAutomations) return;
            if (!await ReviewAsync(owner, "Change team settings", "Apply", $"{team.Name} · {team.Id}", $"New name · {rename}",
                run ? "Members can run their automations on team machines." : "Member automations will no longer run on team machines.")) return;
            await RequireTeamAsync(owner, team);
            Check((await service.UpdateTeamAsync(new(epoch, Server.Id, team.Id, rename == team.Name ? null : rename,
                run == team.RunsMemberAutomations ? null : run), owner.Token)).Status);
        }));
        if (team.Members.Length > 0) edits.Add(new("Set rotation…", owner => SetRotationAsync(owner, team)));
        if (team.OnCall is not null) edits.Add(new("Clear rotation…", async owner =>
        {
            if (!await ReviewAsync(owner, "Clear on-call rotation", "Clear rotation", $"{team.Name} · {team.Id}",
                RotationDetails(team.OnCall), "Requests for the on-call person will go to the whole team.")) return;
            await RequireTeamAsync(owner, team);
            Check((await service.SetOnCallAsync(new(epoch, Server.Id, team.Id, null, team.OnCall.ShiftHours), owner.Token)).Status);
        }));
        if (access.Capabilities.Contains("access.manage")) edits.Add(new("Dissolve…", async owner =>
        {
            if (!await ConfirmRemovalAsync(owner, "Dissolve team", team.Name, team.Id, "Its resources will move to the organization. " +
                "Check the access document afterward and review the changes before signing.", Display(team.Machines.Select(m => m.Name)))) return;
            var current = await RequireTeamAsync(owner, team);
            if (!current.Capabilities.Contains("access.manage")) throw new NativeServerException("Team permissions changed. Refresh first.");
            Check((await service.DissolveTeamAsync(new(epoch, Server.Id, team.Id), owner.Token)).Status);
        }));
    }

    private async Task<FleetAccessOverview> RequireTeamAsync(LibraryWindow owner, FleetAccessTeamView expected)
    {
        var access = await service.AccessAsync(Link, owner.Token);
        Check(access.Status);
        var actual = access.Teams.SingleOrDefault(t => t.Id == expected.Id);
        if (actual is not { CanManage: true } || actual.Name != expected.Name || actual.RunsMemberAutomations != expected.RunsMemberAutomations ||
            !actual.Members.SequenceEqual(expected.Members) || !actual.Machines.SequenceEqual(expected.Machines) ||
            actual.OnCall?.ShiftHours != expected.OnCall?.ShiftHours || !(actual.OnCall?.People ?? []).SequenceEqual(expected.OnCall?.People ?? []))
            throw new NativeServerException("Team membership, settings or permissions changed. Refresh and review the team.");
        return access;
    }

    internal static string[] RotationOrder(FleetAccessTeamView team, IReadOnlyList<string> members, decimal? shiftHours)
    {
        if (!team.CanManage || members.Count is < 1 or > 50 || members.Distinct(StringComparer.Ordinal).Count() != members.Count ||
            members.Any(id => !team.Members.Any(m => m.PersonId == id)))
            throw new NativeServerException("Choose 1–50 members of this team, each once.");
        if (shiftHours is not { } hours || hours is < 1 or > 168 || decimal.Truncate(hours) != hours)
            throw new NativeServerException("A shift must be a whole number of hours between 1 and 168.");
        return [.. members];
    }

    private async Task SetRotationAsync(LibraryWindow owner, FleetAccessTeamView team)
    {
        // The current rotation has display names only. A replacement must explicitly select IDs, including namesakes.
        var shifts = new NumericUpDown { Minimum = 1, Maximum = 168, Increment = 1, Value = team.OnCall?.ShiftHours ?? 12 };
        var current = new List<FleetAccessMemberView>();
        var members = Choices(team.Members.Select(m => $"{m.Name} · {m.PersonId}"));
        var order = Label("");
        var add = new Button { Content = "Add to rotation" };
        var undo = new Button { Content = "Remove last" };
        void Update()
        {
            order.Text = current.Count == 0 ? "No members selected." :
                string.Join("\n", current.Select((m, i) => $"{i + 1}. {m.Name} · {m.PersonId}"));
            add.IsEnabled = members.SelectedIndex >= 0 && current.Count < 50 && !current.Contains(team.Members[members.SelectedIndex]);
            undo.IsEnabled = current.Count > 0;
        }
        members.SelectionChanged += (_, _) => Update();
        add.Click += (_, _) =>
        {
            current.Add(team.Members[members.SelectedIndex]);
            members.SelectedIndex = Array.FindIndex(team.Members, m => !current.Contains(m));
            Update();
        };
        undo.Click += (_, _) =>
        {
            var last = current[^1];
            current.RemoveAt(current.Count - 1);
            members.SelectedIndex = Array.IndexOf(team.Members, last);
            Update();
        };
        Update();
        if (!await AskAsync(owner, "Replace on-call rotation", "Review", Label(team.Name), Label(RotationDetails(team.OnCall)),
            Field("Hours per shift", shifts), Field("Choose members in order", members), new WrapPanel { Children = { add, undo } }, order)) return;
        var ids = RotationOrder(team, current.Select(p => p.PersonId).ToArray(), shifts.Value);
        var hours = (int)shifts.Value!.Value;
        if (!await ReviewAsync(owner, "Start a new rotation", "Start now", $"{team.Name} · {team.Id}",
            $"The first person starts immediately. Shifts last {hours} hours.", order.Text ?? "")) return;
        await RequireTeamAsync(owner, team);
        Check((await service.SetOnCallAsync(new(epoch, Server.Id, team.Id, ids, hours), owner.Token)).Status);
    }
}
