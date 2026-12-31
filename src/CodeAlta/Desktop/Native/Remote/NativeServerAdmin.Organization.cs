using Avalonia.Controls;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Native;

internal sealed partial class NativeServerAdmin
{
    private static string OrganizationDetails(string[] enabled, string? issuer, string? client, string? name, string? claim,
        FleetSignInGroupRoleView[]? roles, string[] domains, string[] tenants, bool everyone, string? newRole, bool requireSso) =>
        $"Enabled methods — {Display(enabled)}\nCompany — {name}\nIssuer — {issuer}\nClient ID — {client}\nRequire SSO — {requireSso}\n" +
        $"Groups claim — {claim}\nGroup roles — {Display(roles?.Select(r => $"{r.Group} → {r.Role}"))}\n" +
        $"Domains — {Display(domains)}\nTenants — {Display(tenants)}\nNew person role — {newRole ?? "default"}" +
        (everyone ? "\nWarning — every account at the provider can join." : "") +
        (roles is { Length: > 0 } ? "\nGroup rules also apply to existing people at their next company sign-in." : "") +
        (newRole == "admin" ? "\nWarning — people outside the mapped groups receive administrator access." : "") +
        (roles?.Any(r => r.Role == "admin") == true ? "\nWarning — one or more groups grant administrator access." : "");

    private void AddOrganizationSettings(List<LibraryEntry> rows, FleetSignInSettingsResult accounts)
    {
        if (accounts.Settings is not { } settings) return;
        var current = OrganizationDetails(settings.Methods.Where(m => m.Enabled).Select(m => m.Id).ToArray(),
            settings.Issuer, settings.ClientId, settings.DisplayName, settings.GroupsClaim, settings.GroupRoles,
            settings.AllowedDomains, settings.AllowedTenants, settings.EveryAccount, settings.NewPersonRole, settings.RequireSso);
        rows.Add(Row("Organization sign-in", $"Version {settings.Version}",
            $"{current}\nClient secret saved — {settings.HasClientSecret}\nRedirect port — {settings.RedirectPort?.ToString() ?? "automatic"}",
            new LibraryAction("Edit sign-in…", owner => EditOrganizationAsync(owner, settings, accounts.Logins.Any(l => l.Method == "passkey")))));
        foreach (var a in accounts.Approvals ?? [])
        {
            var review = OrganizationDetails(a.Enabled, a.Issuer, a.ClientId, a.DisplayName, a.GroupsClaim, a.GroupRoles,
                a.AllowedDomains, a.AllowedTenants, a.EveryAccount, a.NewPersonRole, a.RequireSso) +
                $"\nSecret changed — {a.SecretChanges}\nSecret removed — {a.SecretRemoved}\nEmergency owner — {a.BreakGlassPersonId}" +
                $"\nCompany sign-in off — {a.CompanyOff}\nRequested by {a.RequestedBy}\nExpires {a.ExpiresAt}";
            rows.Add(Row("Review sign-in settings", a.RequestedBy, review, new LibraryAction("Approve…", async owner =>
            {
                if (await ReviewAsync(owner, "Approve only a change you started", "Approve", review))
                    Check((await service.ApproveSignInChangeAsync(new(epoch, Server.Id, a.Id, a.Digest), owner.Token)).Status);
            })));
        }
    }

    private async Task EditOrganizationAsync(LibraryWindow owner, FleetSignInSettingsView settings, bool hasPasskey)
    {
        var methods = settings.Methods.Select(m => new CheckBox { Content = $"{m.Name} · {m.Id}", IsChecked = m.Enabled }).ToArray();
        var checks = new StackPanel();
        foreach (var method in methods) checks.Children.Add(method);
        var issuer = new TextBox { Text = settings.Issuer };
        var client = new TextBox { Text = settings.ClientId, MaxLength = 512 };
        var secret = PrivateField();
        var name = new TextBox { Text = settings.DisplayName, MaxLength = 128 };
        var domains = new TextBox { Text = ListText(settings.AllowedDomains) };
        var tenants = new TextBox { Text = ListText(settings.AllowedTenants) };
        var roles = new CompanyRoleEditor(settings);
        var removeSecret = new CheckBox { Content = "Remove the saved client secret", IsVisible = settings.HasClientSecret };
        var require = new CheckBox { Content = "Require company single sign-on", IsChecked = settings.RequireSso };
        try
        {
            if (!await AskAsync(owner, "Organization sign-in", "Review", Label(Server.Url),
                checks, require, Field("Company issuer (HTTPS)", issuer),
                Field("Client ID", client), Field("New client secret (blank keeps it only for the same issuer and client)", secret),
                removeSecret, Field("Company display name", name), Field("Allowed domains, comma separated", domains),
                Field("Allowed tenant IDs, comma separated", tenants), roles.Content)) return;

            var enabled = settings.Methods.Where((_, i) => methods[i].IsChecked == true).Select(m => m.Id).ToArray();
            var sso = require.IsChecked == true;
            if (sso && (!enabled.Contains("company") || !hasPasskey))
                throw new NativeServerException("Enable company sign-in and link an emergency passkey before requiring SSO.");
            var url = Value(issuer);
            var id = Value(client);
            if ((enabled.Contains("company") || id != null || url != null) &&
                (id == null || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.UserInfo.Length != 0))
                throw new NativeServerException("Enter an HTTPS issuer and a client ID.");
            if (removeSecret.IsChecked == true && !string.IsNullOrEmpty(secret.Text))
                throw new NativeServerException("Choose either removal or a replacement client secret.");
            var clear = settings.HasClientSecret && (settings.Issuer != url || settings.ClientId != id || removeSecret.IsChecked == true);
            var replacement = secret.Text is { Length: > 0 } text ? text : clear ? "" : null;
            var allowedDomains = ListValues(domains.Text);
            var allowedTenants = ListValues(tenants.Text);
            var (claim, groups, fallback, portChange) = roles.Read(settings.RedirectPort);
            var fallbackChange = fallback != (settings.NewPersonRole ?? "member") ? fallback : null;
            if (url is null && settings.Issuer is null && (groups.Length > 0 || fallbackChange != null || portChange != null ||
                replacement != null || allowedDomains.Length > 0 || allowedTenants.Length > 0))
                throw new NativeServerException("Set up the company issuer and client ID before configuring company access.");
            var everyone = url != null && allowedDomains.Length + allowedTenants.Length == 0;
            var review = OrganizationDetails(enabled, url, id, url is null ? null : Value(name), url is null ? null : claim,
                url is null ? null : groups, url is null ? [] : allowedDomains, url is null ? [] : allowedTenants, everyone,
                url is null ? null : fallback, sso);
            var effectivePort = portChange ?? settings.RedirectPort ?? 0;
            var companyChange = url != null ? $"Redirect port · {(effectivePort == 0 ? "automatic" : effectivePort.ToString())}"
                : settings.Issuer != null ? "Remove all company provider settings and group mappings." : "";
            if (!await ReviewAsync(owner, "Change organization sign-in", "Save changes", review, companyChange,
                replacement switch { null => "Client secret unchanged.", "" => "Remove the saved client secret.", _ => "Replace the client secret." })) return;
            var request = new FleetSignInSettingsRequest(epoch, Server.Id, settings.Version, enabled, url, id, replacement,
                Value(name), claim, sso, groups, allowedDomains, allowedTenants, NewPersonRole: fallbackChange, RedirectPort: portChange);
            var result = await ConfirmIdentityAsync(owner, (method, handle, token) =>
                service.SetSignInSettingsAsync(request with { ConfirmWith = method, Handle = handle }, token), result => result.Status, anotherDevice: true);
            if (url != null && result?.Settings is { } saved &&
                ((saved.NewPersonRole ?? "member") != fallback || (saved.RedirectPort ?? 0) != effectivePort || !saved.GroupRoles.SequenceEqual(groups)))
                throw new NativeServerException("The server saved different role or redirect settings. Refresh and verify access before continuing.");
        }
        finally { secret.Text = ""; }
    }
}
