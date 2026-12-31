using CodeAlta.Desktop.Rpc;
using CodeAlta.Fleet.Protocol;

namespace CodeAlta.Desktop.Native;

internal sealed partial class NativeServerAdmin
{
    internal static AccessTarget[] TransferTargets(FleetAccessOverview access, FleetAccessOwnerView owner)
    {
        if (!owner.CanAct || !FleetResourceKinds.Transfers(owner.Kind)) return [];
        var result = access.People.Where(p => p.Status == "active" && p.Joined)
            .Select(p => new AccessTarget("person", p.Id, p.Name)).ToList();
        result.AddRange(access.Teams.Select(t => new AccessTarget("team", t.Id, t.Name)));
        result.Add(new("organization", null, "Organization"));
        return result.Where(t => t.Kind != owner.OwnerKind || (t.Kind != "organization" && t.Id != owner.OwnerId)).ToArray();
    }

    private async Task<IReadOnlyList<LibraryEntry>> OwnershipAsync(CancellationToken token)
    {
        var access = await service.AccessAsync(Link, token);
        Check(access.Status);
        var rows = new List<LibraryEntry>();
        foreach (var transfer in access.Transfers.Where(t => t.State == "offered" && (t.Incoming || t.Outgoing)))
        {
            var detail = $"{transfer.ResourceKind} · {transfer.ResourceName} · {transfer.ResourceId}\n\nFrom {transfer.FromName} to " +
                $"{transfer.ToKind} · {transfer.ToName} · {transfer.ToId}\n\n{transfer.Reason} · {transfer.OfferedAt.LocalDateTime:g}";
            LibraryAction Decision(string verb, string label) => new(label + "…", async owner =>
            {
                if (await ReviewAsync(owner, "Ownership transfer", label, detail))
                    Check((await service.DecideTransferAsync(new(epoch, Server.Id, transfer.Id, verb), owner.Token)).Status);
            });
            var actions = new List<LibraryAction>();
            if (transfer.Incoming)
            {
                actions.Add(Decision("accept", "Accept"));
                actions.Add(Decision("decline", "Decline"));
            }
            if (transfer.Outgoing) actions.Add(Decision("cancel", "Withdraw offer"));
            rows.Add(Row(transfer.ResourceName, $"Offered to {transfer.ToName}", detail, [.. actions]));
        }
        foreach (var item in access.Owners)
        {
            var detail = $"{item.Kind} · {item.Name} · {item.Id}\n\nOwner · {item.OwnerKind} · {item.OwnerName} · {item.OwnerId}" +
                $"\n\nPaused · {item.Paused}\n\nOwner suspended · {item.OwnerSuspended}\n\nAuthor · {item.Author}";
            var actions = new List<LibraryAction>();
            if (item is { Paused: true, CanAct: true, OwnerSuspended: false }) actions.Add(new("Resume…", async owner =>
            {
                if (await ReviewAsync(owner, "Resume work", "Resume", detail, item.Kind == "automation" ?
                    "This computer signs the automation versions and shares them with the current owner’s machines." : "Work can run on this machine again."))
                    Check((await service.ResumeResourceAsync(new(epoch, Server.Id, item.Kind, item.Id), owner.Token)).Status);
            }));
            var targets = TransferTargets(access, item);
            if (targets.Length > 0) actions.Add(new("Offer transfer…", async owner =>
            {
                var choice = TargetPicker(targets);
                if (!await AskAsync(owner, "Transfer ownership", "Review", Label(detail), Field("New owner", choice))) return;
                var recipient = Target(choice);
                if (!await ReviewAsync(owner, "Offer ownership to another party", "Offer transfer", detail, $"New owner · {recipient}",
                    item.Kind == "machine" ? "A team receiving this machine gains access when the change is signed." :
                        "The new owner must accept and resume this automation.")) return;
                var latest = await service.AccessAsync(Link, owner.Token);
                Check(latest.Status);
                var actual = latest.Owners.SingleOrDefault(o => o.Kind == item.Kind && o.Id == item.Id);
                if (actual is null || actual != item || !TransferTargets(latest, actual).Contains(recipient))
                    throw new NativeServerException("Ownership or permissions changed. Refresh first.");
                Check((await service.OfferTransferAsync(new(epoch, Server.Id, item.Kind, item.Id, recipient.Kind, recipient.Id), owner.Token)).Status);
            }));
            rows.Add(Row(item.Name, $"{item.Kind} · {item.OwnerName}" + (item.Paused ? " · paused" : ""), detail, [.. actions]));
        }
        return rows;
    }
}
