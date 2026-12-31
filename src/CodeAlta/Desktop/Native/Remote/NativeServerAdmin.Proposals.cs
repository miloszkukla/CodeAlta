using System.Text.Json;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Fleet.Protocol;
using CodeAlta.Fleet.Protocol.Api;

namespace CodeAlta.Desktop.Native;

internal sealed partial class NativeServerAdmin
{
    private void AddProposals(List<LibraryEntry> rows, FleetAccessOverview access)
    {
        foreach (var proposal in access.Proposals.Where(p => p.State == "open"))
        {
            var review = ProposalReview(access, proposal);
            var source = $"Proposed for {proposal.PersonName} · {proposal.Kind} · {proposal.Id}\n\nSession · {proposal.SessionId}";
            var actions = new List<LibraryAction>();
            if (review is not null) actions.Add(new("Review and apply…", async owner =>
            {
                if (!await ReviewAsync(owner, "Apply an agent’s proposal", "Apply change", source,
                    "This uses your own permissions. The requested operation is", review)) return;
                Check((await service.DecideReviewedProposalAsync(new(epoch, Server.Id, proposal.Id, true), proposal, owner.Token)).Status);
            }));
            actions.Add(new("Dismiss…", async owner =>
            {
                if (await ReviewAsync(owner, "Dismiss proposal", "Dismiss", source, "No access change will be made."))
                    Check((await service.DecideReviewedProposalAsync(new(epoch, Server.Id, proposal.Id, false), proposal, owner.Token)).Status);
            }));
            rows.Add(Row($"Proposal · {proposal.Kind}", proposal.PersonName, source + "\n\n" +
                (review ?? "This change cannot be applied from this account. Check the request in its originating session."), [.. actions]));
        }
    }

    // Describe the exact fields consumed by ApplyProposalAsync. The agent's prose is not authoritative.
    internal static string? ProposalReview(FleetAccessOverview access, FleetAccessProposalView proposal)
    {
        if (proposal.State != "open" || proposal.Payload is not { Length: > 0 and <= 65536 }) return null;
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            using var document = JsonDocument.Parse(proposal.Payload);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            foreach (var field in document.RootElement.EnumerateObject())
            {
                if (field.Value.ValueKind != JsonValueKind.String || field.Value.GetString() is not { Length: > 0 and <= 256 } value ||
                    value.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format) ||
                    !fields.TryAdd(field.Name, value)) return null;
            }
        }
        catch (JsonException) { return null; }

        string? Read(string key) => fields.GetValueOrDefault(key);
        var person = access.People.FirstOrDefault(p => p.Id == Read("personId") && p.Status == "active");
        switch (proposal.Kind)
        {
            case FleetAccessProposalKinds.Role when fields.Count == 2 && person != null && MayManagePerson(access, person) &&
                Read("role") is { } role && Roles(access.Me?.Role, access.Capabilities).Contains(role):
                return $"Change the role of {person.Name} · {person.Id}\n\n{person.Role} → {role}";
            case FleetAccessProposalKinds.TeamMember when person != null && person.Joined &&
                access.Teams.FirstOrDefault(t => t.Id == Read("teamId") && t.CanManage) is { } team:
                var memberRole = Read("role");
                if (fields.Count != (memberRole == null ? 2 : 3) || memberRole != null && !FleetTeamRoles.IsKnown(memberRole)) return null;
                return $"Team · {team.Name} · {team.Id}\n\n{person.Name} · {person.Id}\n\n" +
                    (memberRole == null ? "Remove from team" : $"Set role · {memberRole}");
            case FleetAccessProposalKinds.Team when fields.Count == 1 && access.Capabilities.Contains("access.manage") &&
                Read("name") is { Length: <= 64 } name && !string.IsNullOrWhiteSpace(name):
                return $"Create team · {name}";
            case FleetAccessProposalKinds.Transfer when fields.Count == (Read("toId") == null ? 3 : 4):
                var resource = access.Owners.FirstOrDefault(o => o.Kind == Read("resourceKind") && o.Id == Read("resourceId"));
                if (resource == null) return null;
                var recipient = TransferTargets(access, resource).FirstOrDefault(t => t.Kind == Read("toKind") && t.Id == Read("toId"));
                return recipient == null ? null : $"Offer {resource.Kind} · {resource.Name} · {resource.Id}\n\nFrom {resource.OwnerName} to {recipient}";
            case FleetAccessProposalKinds.Grant when fields.Count == (Read("scopeId") == null ? 4 : 5) && Read("capability") is { } permission:
                var scope = GrantScopes(access, permission).FirstOrDefault(t => t.Kind == Read("scopeKind") && t.Id == Read("scopeId"));
                var subject = Read("subjectId");
                var subjectName = Read("subjectKind") switch
                {
                    "person" => access.People.FirstOrDefault(p => p.Id == subject && p.Status == "active")?.Name,
                    "team" => access.Teams.FirstOrDefault(t => t.Id == subject)?.Name,
                    _ => null,
                };
                if (scope == null || subjectName == null) return null;
                return $"Grant · {permission}\n\nRecipient · {Read("subjectKind")} · {subjectName} · {subject}\n\nScope · {scope}\n\nNo expiration date.";
            default:
                return null;
        }
    }
}
