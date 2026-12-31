using Avalonia.Controls;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Fleet.Protocol;

namespace CodeAlta.Desktop.Native;

internal sealed partial class NativeServerAdmin
{
    internal static string[] Roles(string? role, IReadOnlyList<string> capabilities) =>
        !capabilities.Contains("access.manage") ? [] :
            [.. FleetOrganizationRoles.All.Where(candidate => role == "owner" || candidate is not ("owner" or "admin"))];

    private async Task<IReadOnlyList<LibraryEntry>> PeopleAsync(CancellationToken token)
    {
        var access = await service.AccessAsync(Link, token);
        Check(access.Status);
        var roles = Roles(access.Me?.Role, access.Capabilities);
        var actions = new List<LibraryAction>();
        if (roles.Length > 0)
        {
            actions.Add(new("Invite…", async owner =>
            {
                var name = new TextBox { MaxLength = 64 };
                var role = Choices(roles, "member");
                if (!await AskAsync(owner, "Invite person", "Review", Field("Name", name), Field("Organization role", role))) return;
                var invite = new FleetAccessInviteRequest(epoch, Server.Id, Required(name), Selected(role));
                if (!await ReviewAsync(owner, "Create invitation", "Invite", $"Invite {invite.Name} as {invite.Role}?", "Anyone with the code can use this invitation.")) return;
                await InvitationAsync(owner, await service.InvitePersonAsync(invite, owner.Token));
            }));
            actions.Add(new("New team…", async owner =>
            {
                var name = new TextBox { MaxLength = 64 };
                if (await AskAsync(owner, "New team", "Create", Label(Server.Url), Field("Team name", name)))
                    Check((await service.CreateTeamAsync(new(epoch, Server.Id, Required(name)), owner.Token)).Status);
            }));
        }
        if (access.Signer && access.Document?.Pending.Length > 0) actions.Add(new("Review access changes…", async owner =>
        {
            var preview = await service.PrepareAccessDocumentAsync(Link, owner.Token);
            Check(preview.Status);
            if (preview.Changes.Length > 0 && await ReviewAsync(owner, $"Access document {preview.Number}", "Sign changes", preview.Changes))
                Check((await service.SignAccessDocumentAsync(new(epoch, Server.Id, preview.Changes), owner.Token)).Status);
        }));
        var rows = new List<LibraryEntry>
        {
            Row("My access", $"{access.Me?.Name} · {access.Me?.Role}", $"Capabilities · {Display(access.Capabilities)}\n\nPending · {Display(access.Document?.Pending)}",
                [.. actions]),
        };
        AddProposals(rows, access);
        foreach (var person in access.People)
        {
            var edits = new List<LibraryAction>();
            if (MayManagePerson(access, person))
            {
                AddPersonActions(edits, access, person);
                edits.Add(new("Change role…", async view =>
                {
                    var role = Choices(roles, person.Role);
                    if (!await AskAsync(view, "Organization role", "Review", Field(person.Name, role))) return;
                    if (await ReviewAsync(view, "Change access", "Change role", $"{person.Name} · {person.Id}", $"{person.Role} → {Selected(role)}"))
                        Check((await service.SetPersonRoleAsync(new(epoch, Server.Id, person.Id, Selected(role)), view.Token)).Status);
                }));
                if (person.CanReinvite) edits.Add(new("New invitation…", async view =>
                {
                    if (await ReviewAsync(view, "Replace invitation", "Replace", $"Issue a new invitation to {person.Name} as {person.Role}? The old code will stop working."))
                        await InvitationAsync(view, await service.ReinvitePersonAsync(new(epoch, Server.Id, person.Id), view.Token));
                }));
            }
            rows.Add(Row(person.Name, $"{person.Role} · {(person.Joined ? person.Status : "Invited")}", $"{person.Id}\n\n{person.Devices} devices\n\n" +
                string.Join("\n\n", person.Teams.Select(t => $"{t.TeamName} · {t.Role}")), [.. edits]));
        }
        foreach (var team in access.Teams)
        {
            var edits = new List<LibraryAction>();
            var people = access.People.Where(p => p.Status == "active" && p.Joined).ToArray();
            if (team.CanManage && people.Length > 0) edits.Add(new("Edit membership…", async owner =>
            {
                var person = Choices(people.Select(p => $"{p.Name} · {p.Id}"));
                var role = Choices(["member", "maintainer", "Remove"]);
                if (!await AskAsync(owner, "Team membership", "Review", Label(team.Name), Field("Person", person), Field("Role", role))) return;
                var target = people[person.SelectedIndex];
                if (!await ReviewAsync(owner, "Change membership", "Apply", $"{team.Name} · {target.Name} · {target.Id}", Selected(role))) return;
                Check((await service.SetTeamMemberAsync(new(epoch, Server.Id, team.Id, target.Id, role.SelectedIndex == 2 ? null : Selected(role)), owner.Token)).Status);
            }));
            AddTeamActions(edits, access, team);
            rows.Add(Row(team.Name, $"Team · {team.Members.Length} people", $"{RotationDetails(team.OnCall)}\n\n" +
                $"Run members’ automations · {team.RunsMemberAutomations}\n\nMachines · {Display(team.Machines.Select(m => m.Name))}\n\n" +
                string.Join("\n\n", team.Members.Select(m => $"{m.Name} · {m.Role}")), [.. edits]));
        }
        return rows;
    }

    private async Task InvitationAsync(LibraryWindow view, FleetAccessInvitation result)
    {
        Check(result.Status);
        if (result.Token is { } code) await ShowSecretAsync(view, "Invitation code", $"{result.ServerUrl ?? Server.Url}\nExpires {result.ExpiresAt?.LocalDateTime:g}", code);
    }

    private async Task<IReadOnlyList<LibraryEntry>> SecretsAsync(CancellationToken token)
    {
        var result = await service.SecretsAsync(Link, token);
        Check(result.Status);
        var rows = new List<LibraryEntry>();
        foreach (var approval in result.Approvals)
        {
            var review = $"{approval.Environment} · {approval.Machine}\n\n{approval.Title}\n\nRun {approval.RunId} · {approval.RequestedAt.LocalDateTime:g}";
            LibraryAction[] actions = approval.MayApprove && approval.Status == "pending" && !string.IsNullOrEmpty(approval.Review)
                ? [new("Approve run…", async owner =>
                {
                    if (await ReviewAsync(owner, "Check the machine and environment", "Approve run", review))
                        Check((await service.ApproveRunAsync(new(epoch, Server.Id, approval.Id, approval.Review), owner.Token)).Status);
                })] : [];
            rows.Add(Row(approval.Title ?? approval.RunId, $"Approval · {approval.Status}", review, actions));
        }
        rows.Add(Row("Stored values", $"{result.Secrets.Length} entries", "Values are sealed for your controllers. Grant access to individual machines separately.",
            new LibraryAction("New secret…", async owner =>
            {
                var name = new TextBox { MaxLength = 128 };
                var value = PrivateField(65536);
                var scopes = Scopes([], result.Spaces, result.Projects).Concat(result.Environments.Where(e => e.Verified)
                    .Select(e => new ScopeTarget("environment", e.Id, e.Name))).ToArray();
                var scope = new ComboBox { ItemsSource = scopes, SelectedIndex = 0 };
                var hostOnly = new CheckBox { Content = "Host only", IsChecked = true };
                try
                {
                    if (!await AskAsync(owner, "New secret", "Review", Field("Name", name), Field("Value", value), Field("Scope", scope), hostOnly)) return;
                    if (scope.SelectedItem is not ScopeTarget target) throw new NativeServerException("Choose a scope first.");
                    var key = Required(name);
                    if (!await ReviewAsync(owner, "Store secret", "Save", $"{key} · {target}",
                        "New secrets start without machine copies. Use Rotate to change an existing secret.")) return;
                    if (target.Kind == "environment")
                    {
                        var definition = result.Environments.Single(e => e.Id == target.Id && e.Verified);
                        var fresh = await service.SecretsAsync(Link, owner.Token);
                        Check(fresh.Status);
                        VerifyEnvironment(fresh.Environments, definition, definition.Name);
                    }
                    Check((await service.StoreSecretAsync(new(epoch, Server.Id, "secret", key, target.Kind, target.Id, value.Text ?? "",
                        hostOnly.IsChecked == true, []), createOnly: true, owner.Token)).Status);
                }
                finally { value.Text = ""; }
            })));
        foreach (var secret in result.Secrets)
        {
            var detail = $"{secret.Name} · {secret.ScopeLabel} · version {secret.Version}\n\nHolders · {Display(secret.Holders.Select(h => h.Name))}" +
                $"\n\nFlagged · {Display(secret.Flagged.Select(h => h.Name))}";
            var actions = new List<LibraryAction>
            {
                new("Rotate…", async owner =>
                {
                    var value = PrivateField(65536);
                    try
                    {
                        if (await AskAsync(owner, "Replace value for current holders", "Rotate", Label(Server.Url), Label(detail), Field("New value", value)))
                            Check((await service.RotateSecretAsync(new(epoch, Server.Id, secret.Id, value.Text ?? ""), owner.Token)).Status);
                    }
                    finally { value.Text = ""; }
                }),
                new("Delete…", async owner =>
                {
                    if (await ReviewAsync(owner, "Delete value and all copies", "Delete", detail))
                        Check((await service.DeleteSecretAsync(new(epoch, Server.Id, secret.Id), owner.Token)).Status);
                }),
            };
            if (result.Machines.Length > 0) actions.Add(new("Machine access…", async owner =>
            {
                var target = Choices(result.Machines.Select(m => $"{m.Name} · {m.Id}"));
                if (!await AskAsync(owner, "Machine access", "Review", Label(detail), Field("Machine", target))) return;
                var machine = result.Machines[target.SelectedIndex];
                var grant = !secret.Holders.Any(h => h.Id == machine.Id);
                var request = new FleetSecretMachineRequest(epoch, Server.Id, secret.Id, machine.Id);
                if (!await ReviewAsync(owner, "Machine access", grant ? "Grant a copy" : "Withdraw copy", detail, $"{machine.Name} · {machine.Id}")) return;
                Check((grant ? await service.GrantSecretAsync(request, owner.Token) : await service.WithdrawSecretAsync(request, owner.Token)).Status);
            }));
            rows.Add(Row(secret.Name, $"{secret.Kind} · {secret.ScopeKind} · {secret.ScopeLabel}", detail, [.. actions]));
        }
        rows.AddRange(result.Environments.Select(env => Row(env.Name, env.Verified ? "Verified environment" : "Unverified environment",
            $"Approvers · {Display(env.ApproverNames)}\n\nMachine labels · {Display(env.Labels)}\n\nAutomations · {Display(env.Automations)}")));
        return rows;
    }
}
