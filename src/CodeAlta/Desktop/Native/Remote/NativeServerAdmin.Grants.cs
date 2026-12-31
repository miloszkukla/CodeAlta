using Avalonia.Controls;
using Avalonia.Input.Platform;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Fleet.Protocol;

namespace CodeAlta.Desktop.Native;

internal sealed partial class NativeServerAdmin
{
    internal sealed record AccessTarget(string Kind, string? Id, string Name)
    {
        public override string ToString() => Kind == "organization" ? "Entire organization" : $"{Kind} · {Name} · {Id}";
    }

    private static readonly string[] GrantCapabilities =
    [
        "machine.start", "machine.manage", "automation.run", "automation.approve", "run.view-facts", "budget.set",
        "statistics.view-team", "statistics.view-per-person", "audit.read", "machine.logs", "session.view-content",
    ];

    internal static AccessTarget[] GrantScopes(FleetAccessOverview access, string capability)
    {
        if (!GrantCapabilities.Contains(capability) || !FleetCapabilities.IsKnown(capability)) return [];
        if (capability == "session.view-content")
            return access.Sessions.Select(s => new AccessTarget("resource", $"session:{s.Id}", $"{s.Title} · {s.MachineName}")).ToArray();
        var result = access.Owners.Where(o => o.Kind == "machine")
            .Select(m => new AccessTarget("resource", $"machine:{m.Id}", m.Name)).ToList();
        if (!FleetCapabilities.IsContent(capability))
        {
            result.AddRange(access.Teams.Select(t => new AccessTarget("team", t.Id, t.Name)));
            result.Add(new("organization", null, "Organization"));
        }
        return [.. result];
    }

    internal static AccessTarget[] IdentityOwners(FleetAccessOverview access)
    {
        var result = access.Teams.Where(t => t.CanManage).Select(t => new AccessTarget("team", t.Id, t.Name)).ToList();
        if (access.Capabilities.Contains("access.manage")) result.Add(new("organization", null, "Organization"));
        return [.. result];
    }

    private static ComboBox TargetPicker(AccessTarget[] options) =>
        new() { ItemsSource = options, PlaceholderText = "Choose one", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };

    private static AccessTarget Target(ComboBox picker) => picker.SelectedItem as AccessTarget ?? throw new NativeServerException("Choose a target first.");

    private async Task<IReadOnlyList<LibraryEntry>> GrantsAsync(CancellationToken token)
    {
        var access = await service.AccessAsync(Link, token);
        Check(access.Status);
        var actions = new List<LibraryAction> { new("New grant…", view => GrantAsync(view, access)) };
        if (access.Capabilities.Contains("access.review")) actions.Add(new("Copy access review…", CopyReviewAsync));
        var rows = new List<LibraryEntry>
        {
            Row("Access grants", $"{access.Grants.Length} entries", "Choose who may do what and where. Content access requires one resource. " +
                "Some changes wait for signing in People & access.", [.. actions]),
        };
        foreach (var grant in access.Grants)
        {
            var detail = $"{grant.SubjectKind} · {grant.SubjectName} · {grant.SubjectId}\n\n{grant.Capability}\n\n" +
                $"{grant.ScopeKind} · {grant.ScopeName} · {grant.ScopeId}\n\nExpires · {grant.ExpiresAt?.LocalDateTime.ToString("g") ?? "never"}";
            var edits = new List<LibraryAction>();
            if (grant.Status == "pending_keys" && grant.SubjectKind is "person" or "team" &&
                grant.ScopeKind == "resource" && grant.ScopeId?.StartsWith("session:", StringComparison.Ordinal) == true &&
                grant.Capability == "session.view-content")
                edits.Add(new("Confirm keys…", async owner =>
                {
                    if (!await ReviewAsync(owner, "Share sealed session keys", "Share keys", detail,
                        "The recipient’s devices will be able to decrypt the shared title. Verify the recipient and session IDs.")) return;
                    Check((await service.ConfirmGrantKeysAsync(new(epoch, Server.Id, grant.Id, grant.SubjectKind,
                        grant.SubjectId, grant.Capability, grant.ScopeId), owner.Token)).Status);
                }));
            if (grant.Status is "active" or "pending_keys") edits.Add(new("Revoke…", async owner =>
            {
                if (await ReviewAsync(owner, "Revoke access", "Revoke", detail))
                    Check((await service.RevokeGrantAsync(new(epoch, Server.Id, grant.Id), owner.Token)).Status);
            }));
            rows.Add(Row(grant.SubjectName, $"{grant.Capability} · {grant.Status}", detail, [.. edits]));
        }
        var owners = IdentityOwners(access);
        rows.Add(Row("Service identities", $"{access.Identities.Length} entries",
            "Team and organization automations use these identities with account credentials. New identities start disabled.",
            owners.Length > 0 ? [new("New identity…", view => CreateIdentityAsync(view, owners))] : []));
        foreach (var identity in access.Identities)
        {
            var detail = $"{identity.Name} · {identity.Id}\n\n{identity.OwnerKind} · {identity.OwnerName}";
            var change = identity.Enabled ? "Disable" : "Enable";
            rows.Add(Row(identity.Name, $"Service identity · {(identity.Enabled ? "enabled" : "disabled")}", detail,
                new LibraryAction(change + "…", async owner =>
                {
                    if (await ReviewAsync(owner, $"{change} service identity", change, detail,
                        identity.Enabled ? "Automations using this identity may stop." : "This identity can run unattended automations."))
                        Check((await service.EnableServiceIdentityAsync(new(epoch, Server.Id, identity.Id, !identity.Enabled), owner.Token)).Status);
                })));
        }
        AddSharedProviders(rows, access);
        return rows;
    }

    private async Task GrantAsync(LibraryWindow view, FleetAccessOverview access)
    {
        var subjects = access.People.Where(p => p.Status == "active").Select(p => new AccessTarget("person", p.Id, p.Name))
            .Concat(access.Teams.Select(t => new AccessTarget("team", t.Id, t.Name))).ToArray();
        var recipient = TargetPicker(subjects);
        var capability = Choices(GrantCapabilities);
        var scope = TargetPicker([]);
        var key = new CheckBox { Content = "Share the sealed title of a private session" };
        var note = Label("");
        void Update()
        {
            var choice = capability.SelectedItem as string ?? "";
            var available = GrantScopes(access, choice);
            scope.SelectedIndex = -1;
            scope.ItemsSource = available;
            key.IsVisible = choice == "session.view-content";
            key.IsChecked = false;
            note.Text = available.Length > 0 ? "" : key.IsVisible ? "No shareable session titles are available." : "No eligible resources.";
        }
        capability.SelectionChanged += (_, _) => Update();
        Update();
        if (!await AskAsync(view, "Grant access", "Review", Field("Recipient", recipient), Field("Capability", capability),
            Field("Scope", scope), note, key)) return;
        var who = Target(recipient);
        var where = Target(scope);
        var permission = Selected(capability);
        var shareKey = key.IsChecked == true && permission == "session.view-content";
        if (!GrantScopes(access, permission).Contains(where) || who.Id is null || !subjects.Contains(who))
            throw new NativeServerException("Choose a valid recipient and scope.");
        if (!await ReviewAsync(view, "Create access grant", "Grant", $"Recipient · {who}", permission, $"Scope · {where}",
            "No expiration date.", shareKey ? "The sealed title will need a separate key confirmation." : "")) return;
        Check((await service.CreateGrantAsync(new(epoch, Server.Id, who.Kind, who.Id, permission, where.Kind, where.Id, shareKey), view.Token)).Status);
    }

    private async Task CreateIdentityAsync(LibraryWindow view, AccessTarget[] owners)
    {
        var name = new TextBox { MaxLength = 64 };
        var owner = TargetPicker(owners);
        if (!await AskAsync(view, "New service identity", "Review", Field("Name", name), Field("Owner", owner))) return;
        var target = Target(owner);
        if (await ReviewAsync(view, "Create disabled identity", "Create", Required(name), target.ToString()))
            Check((await service.CreateServiceIdentityAsync(new(epoch, Server.Id, Required(name), target.Kind, target.Id), view.Token)).Status);
    }

    private async Task CopyReviewAsync(LibraryWindow view)
    {
        var result = await service.AccessReviewAsync(Link, view.Token);
        Check(result.Status);
        if (result.Csv is null || view.Clipboard is not { } clipboard) throw new NativeServerException("Clipboard or access report unavailable.");
        if (await ReviewAsync(view, "Copy access review", "Copy CSV", $"{result.Lines} rows detailing who can do what.",
            "The clipboard may be visible to other applications.")) await clipboard.SetTextAsync(result.Csv);
    }
}
