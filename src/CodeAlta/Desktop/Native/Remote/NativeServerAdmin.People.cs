using Avalonia.Controls;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Native;

internal sealed partial class NativeServerAdmin
{
    internal static bool MayManagePerson(FleetAccessOverview access, FleetAccessPersonView person) =>
        !person.IsMe && person.Status == "active" && access.Me is { Status: "active" } me && me.Id != person.Id &&
        Roles(me.Role, access.Capabilities).Contains(person.Role);

    internal static AccessTarget[] Successors(FleetAccessOverview access, FleetAccessPersonView person)
    {
        if (!MayManagePerson(access, person)) return [];
        return [
            .. access.People.Where(p => p.Status == "active" && p.Joined && p.Id != person.Id).Select(p => new AccessTarget("person", p.Id, p.Name)),
            .. access.Teams.Select(t => new AccessTarget("team", t.Id, t.Name)),
            new("organization", null, "Organization"),
        ];
    }

    private async Task<bool> ConfirmRemovalAsync(LibraryWindow owner, string action, string name, string id, string warning, string detail)
    {
        var confirmation = new TextBox();
        if (!await AskAsync(owner, action, action, Label(Server.Url), Label($"{name} · {id}"), Label(detail), Label(warning),
            Field("Type the exact name to confirm", confirmation))) return false;
        if (!string.Equals(confirmation.Text, name, StringComparison.Ordinal))
            throw new NativeServerException("The name did not match. No change was made.");
        return true;
    }

    private async Task<FleetAccessOverview> RequirePersonAsync(LibraryWindow view, FleetAccessPersonView person)
    {
        var access = await service.AccessAsync(Link, view.Token);
        Check(access.Status);
        var latest = access.People.SingleOrDefault(p => p.Id == person.Id);
        if (latest is null || !MayManagePerson(access, latest) || latest.Name != person.Name || latest.Role != person.Role ||
            latest.Joined != person.Joined || latest.CanReinvite != person.CanReinvite || latest.Devices != person.Devices)
            throw new NativeServerException("This account or its permissions changed. Refresh and review it.");
        return access;
    }

    private void AddPersonActions(List<LibraryAction> edits, FleetAccessOverview access, FleetAccessPersonView person)
    {
        edits.Add(new("Rename…", async view =>
        {
            var name = new TextBox { Text = person.Name, MaxLength = 64 };
            if (!await AskAsync(view, "Rename person", "Rename", Label(Server.Url), Label($"{person.Name} · {person.Id}"), Field("Display name", name))) return;
            var updated = Required(name);
            if (updated == person.Name) return;
            await RequirePersonAsync(view, person);
            Check((await service.RenamePersonAsync(new(epoch, Server.Id, person.Id, updated), view.Token)).Status);
        }));
        if (!person.Joined && person.CanReinvite) edits.Add(new("Cancel invitation…", async view =>
        {
            if (!await ReviewAsync(view, "Delete unclaimed invitation", "Delete invitation", $"{person.Name} · {person.Id}",
                "The invitation code will stop working. This removes the unclaimed account.")) return;
            await RequirePersonAsync(view, person);
            var result = await service.DeletePersonAsync(new(epoch, Server.Id, person.Id), view.Token);
            if (result.Status == "access.conflict")
                throw new NativeServerException("This invitation is already referenced. Refresh and review removal from the organization.");
            Check(result.Status);
        }));
        edits.Add(new("Remove person…", view => DeprovisionAsync(view, access, person)));
    }

    private static string[] AssetsOf(FleetAccessOverview access, FleetAccessPersonView person) =>
        access.Owners.Where(o => o.OwnerKind == "person" && o.OwnerId == person.Id)
            .Select(o => $"{o.Kind} · {o.Name} · {o.Id}").Order(StringComparer.Ordinal).ToArray();

    private async Task DeprovisionAsync(LibraryWindow view, FleetAccessOverview access, FleetAccessPersonView person)
    {
        var successor = TargetPicker(Successors(access, person));
        var owned = AssetsOf(access, person);
        if (!await AskAsync(view, "Remove person", "Review", Label($"{person.Name} · {person.Role} · {person.Id}"),
            Label($"Devices · {person.Devices}\n\nVisible resources · {Display(owned)}"), Field("Transfer all resources to", successor))) return;
        var selected = Target(successor);
        if (!await ConfirmRemovalAsync(view, "Remove person", person.Name, person.Id,
            "The account is suspended immediately and its devices are signed out. Transferred work is paused. " +
            "A signer must review the access document to stop work on team machines.",
            $"All resources go to {selected}.\n\n{Display(owned)}")) return;
        var fresh = await RequirePersonAsync(view, person);
        if (!Successors(fresh, person).Contains(selected) || !owned.SequenceEqual(AssetsOf(fresh, person)))
            throw new NativeServerException("The successor or ownership changed. Refresh and review the removal.");
        var result = await service.DeprovisionPersonAsync(new(epoch, Server.Id, person.Id,
            selected.Kind == "organization" ? null : selected.Kind, selected.Id), view.Token);
        Check(result.Status);
        var pending = result.NotRevoked.Length > 0
            ? $"The server blocks this account, but device revocation is incomplete. Check these device IDs · {Display(result.NotRevoked)}"
            : "No device revocations are pending.";
        await ReviewAsync(view, "Account suspended", "Close", $"Transferred resources · {result.Transferred}", pending,
            "Review and sign pending changes in My access, or contact a signer.");
    }
}
