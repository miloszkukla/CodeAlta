using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Fleet.Protocol.Api;
using CodeAlta.Fleet.Server;

namespace CodeAlta.Desktop.Native;

internal sealed partial class NativeServerAdmin
{
    internal async Task<string?> ConnectAsync(Window owner, string address, ConnectMode mode, string? enrollment, CancellationToken token)
    {
        if (!FleetServerAddress.TryParse(address, out var url, out _)) throw new NativeServerException("Enter a valid server address first.");
        if (url.Scheme == "http" && !url.IsLoopback && !await AskAsync(owner, "Unencrypted connection", "Continue",
            Label(url.AbsoluteUri), Label("This connection uses HTTP. Continue only on a trusted private network."))) return null;

        if (mode == ConnectMode.SignIn)
        {
            var methods = await service.SignInMethodsAsync(new(epoch, address), token);
            Check(methods.Status);
            var options = methods.Methods.Where(m => FleetSignInMethods.IsKnown(m.Id)).ToArray();
            if (options.Length == 0) throw new NativeServerException("No sign-in methods are available. Ask for an enrollment token.");
            var choice = Choices(options.Select(m => $"{m.Name} · {m.Id}" + (m.BreakGlass ? " · emergency owner" : "")));
            if (!await AskAsync(owner, "Join organization", "Sign in", Label(url.AbsoluteUri), Label(methods.Organization ?? ""),
                Field(methods.SsoRequired ? "Single sign-on required" : "Sign-in method", choice))) return null;
            var method = options[choice.SelectedIndex].Id;
            var result = await WithSignInAsync(owner, token, async (panel, ct) =>
            {
                var handle = await CodeAsync(panel, new(epoch, method, address, null), ct);
                return await service.JoinWithSignInAsync(new(epoch, address, method, handle), ct);
            });
            Check(result.Status);
            return $"Signed in as {result.Person}. Check device approval below.";
        }

        FleetServerResult linked;
        if (mode == ConnectMode.Enrollment)
        {
            if (string.IsNullOrWhiteSpace(enrollment)) throw new NativeServerException("Enter the enrollment token.");
            if (!await AskAsync(owner, "Join this server?", "Join", Label(url.AbsoluteUri), Label("Only join an organization you trust to manage this device."))) return null;
            linked = await service.JoinAsync(new(epoch, address, enrollment), token);
        }
        else
        {
            var setup = mode == ConnectMode.Setup;
            var input = PrivateField(setup ? 128 : 1024);
            var name = new TextBox { MaxLength = 128, Text = service.PersonName?.Invoke() };
            var org = new TextBox { MaxLength = 128 };
            var ok = setup
                ? await AskAsync(owner, "Set up an existing CodeAlta Server", "Become owner", Label(url.AbsoluteUri),
                    Field("Setup code printed by the server", input), Field("Owner name", name), Field("Organization name (optional)", org))
                : await AskAsync(owner, "Recover access", "Recover", Label(url.AbsoluteUri),
                    Label("Use your recovery key to restore access and keys to this computer."), Field("Recovery words", input));
            if (!ok) return null;
            try
            {
                linked = setup ? await service.CreateAsync(new(epoch, address, Required(input), Required(name), Value(org)), token)
                    : await service.RecoverAsync(new(epoch, address, Required(input)), token);
            }
            finally { input.Text = ""; }
        }
        Check(linked.Status);
        if (linked.RecoveryWords is { Length: > 0 } words) await ShowSecretAsync(owner, "Recovery key", url.AbsoluteUri, words);
        else if (mode == ConnectMode.Setup) return "Server set up. Create a recovery key under Sign-in & recovery.";
        return "Server linked. Check device approval below.";
    }

    private static async Task<T> WithSignInAsync<T>(Window owner, CancellationToken token, Func<StackPanel, CancellationToken, Task<T>> run)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var cancel = new Button { Content = "Cancel", IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right };
        var body = new StackPanel { Spacing = 10, Children = { Label("Complete sign-in in your browser or approve on your other computer.") } };
        var dialog = new Window
        {
            Title = "Sign in to CodeAlta Server", Width = 480, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel { Margin = new Thickness(18), Spacing = 15, Children = { body, cancel } },
        };
        cancel.Click += (_, _) => dialog.Close();
        dialog.Closed += (_, _) => lifetime.Cancel();
        var shown = dialog.ShowDialog(owner);
        try { return await run(body, lifetime.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new NativeServerException("Sign-in canceled."); }
        finally
        {
            if (dialog.IsVisible) dialog.Close();
            await shown;
        }
    }

    internal static bool ValidCode(FleetSignInCodeView code) =>
        code.UserCode is { Length: > 0 and <= 64 } && code.UserCode.All(c => c is >= '!' and <= '~')
        && code.Handle is { Length: >= 8 and <= 64 } && code.Handle.All(char.IsAsciiHexDigitLower)
        && Uri.TryCreate(code.Url, UriKind.Absolute, out var page) && page.UserInfo.Length == 0
        && (page.Scheme == "https" || page.Scheme == "http" && page.IsLoopback);

    private async Task<string?> CodeAsync(StackPanel panel, FleetSignInCodeRequest request, CancellationToken token)
    {
        if (!FleetSignInMethods.UsesDeviceCode(request.Method)) return null;
        var started = await service.StartSignInCodeAsync(request, token);
        Check(started.Status);
        if (started.Code is not { } code || !ValidCode(code)) throw new NativeServerException("The sign-in code or verification page is invalid.");
        token.ThrowIfCancellationRequested();
        panel.Children.Clear();
        panel.Children.Add(Label($"Enter this code on the provider’s page. Do not share it.\n\n{code.Url}"));
        panel.Children.Add(new SelectableTextBlock { Text = code.UserCode, FontSize = 22 });
        var open = new Button { Content = "Open sign-in page" };
        open.Click += (_, _) =>
        {
            if (service.OpenSignInPage(new(epoch, code.Handle)).Status != "ok") open.Content = "Open the page above manually";
        };
        panel.Children.Add(open);
        return code.Handle;
    }

    // Only the server can decide whether a second sign-in is necessary. A cancellation never retries a write.
    private async Task<T?> ConfirmIdentityAsync<T>(LibraryWindow owner, Func<string?, string?, CancellationToken, Task<T>> send,
        Func<T, string> status, bool anotherDevice = false) where T : class
    {
        var result = await send(null, null, owner.Token);
        if (status(result) == "sign_in.confirmation_required")
        {
            var accounts = await service.SignInSettingsAsync(Link, owner.Token);
            Check(accounts.Status);
            var methods = accounts.Logins.Select(l => l.Method).Where(FleetSignInMethods.IsKnown).Distinct().ToArray();
            if (anotherDevice) methods = [.. methods, "device"];
            if (methods.Length == 0) throw new NativeServerException("Link a sign-in method first.");
            var choice = Choices(methods);
            if (!await AskAsync(owner, "Confirm your identity", "Sign in", Label(Server.Url), Field(anotherDevice ? "Use a linked account or choose device to approve on another computer" : "Sign in again using a linked account", choice))) return null;
            var method = Selected(choice);
            result = await WithSignInAsync(owner, owner.Token, async (panel, token) =>
            {
                var handle = await CodeAsync(panel, new(epoch, method, null, Server.Id, FleetSignInPurposes.Confirm), token);
                return await send(method, handle, token);
            });
        }
        Check(status(result));
        return result;
    }

    private async Task<IReadOnlyList<LibraryEntry>> AccountsAsync(CancellationToken token)
    {
        var accounts = await service.SignInSettingsAsync(Link, token);
        Check(accounts.Status);
        var rows = new List<LibraryEntry>
        {
            Row("Sign-in methods", $"{accounts.Logins.Length} linked", $"Manage your sign-in methods for {Server.Url}.",
                new LibraryAction("Link account or passkey…", view => LinkAccountAsync(view, accounts))),
        };
        if (Server.RecoveryKey is not null)
        {
            var status = await service.StatusAsync(new(epoch), token);
            Check(status.Status);
            var exists = status.Servers.FirstOrDefault(s => s.Id == Server.Id)?.RecoveryKey;
            if (exists.HasValue) rows.Add(Row("Recovery key", exists.Value ? "Active" : "Not created",
                "Use a recovery key if you lose access to your devices. Creating a new key invalidates the old one.",
                new LibraryAction(exists.Value ? "Replace key…" : "Create key…", async owner =>
                {
                    if (!await ReviewAsync(owner, "Create recovery key", "Create key", "Any previous key will stop working. Save the new words now.")) return;
                    var result = await ConfirmIdentityAsync(owner, (method, handle, ct) =>
                        service.CreateRecoveryKeyAsync(new(epoch, Server.Id, method, handle), ct), r => r.Status);
                    if (result?.Words is { Length: > 0 } words) await ShowSecretAsync(owner, "Recovery key", Server.Url, words);
                })));
        }
        foreach (var login in accounts.Logins)
        {
            LibraryAction[] actions = login is { Method: not "company", Id.Length: > 0 } ?
                [new("Remove…", async owner =>
                {
                    if (await ReviewAsync(owner, "Remove sign-in method", "Remove", $"{login.Name} · {login.Method}\nYou will lose this way of signing in."))
                        Check((await service.RemoveSignInLoginAsync(new(epoch, Server.Id, login.Id), owner.Token)).Status);
                })] : [];
            rows.Add(Row(login.Name, login.Method, $"Linked {login.CreatedAt}\n\nLast used {login.LastUsedAt ?? "never"}", actions));
        }
        foreach (var approval in accounts.LinkApprovals ?? [])
        {
            var review = $"Link {approval.Method} requested by {approval.RequestedBy}. Expires {approval.ExpiresAt}.";
            rows.Add(Row("Link request", approval.Method, review, new LibraryAction("Approve…", async owner =>
            {
                if (await ReviewAsync(owner, "Only approve a request you started", "Approve link", review))
                    Check((await service.ApproveSignInLinkAsync(new(epoch, Server.Id, approval.Id, approval.Digest), owner.Token)).Status);
            })));
        }
        AddOrganizationSettings(rows, accounts);
        return rows;
    }

    private async Task LinkAccountAsync(LibraryWindow view, FleetSignInSettingsResult accounts)
    {
        var offered = accounts.Offered?.Select(m => m.Id) ?? accounts.Settings?.Methods.Where(m => m.Enabled && m.Available).Select(m => m.Id)
            ?? ["google", "github", "microsoft"];
        var method = Choices(offered.Append("passkey").Where(FleetSignInMethods.IsKnown).Distinct());
        var logins = accounts.Logins.Select(l => l.Method).Where(FleetSignInMethods.IsKnown).Distinct().ToList();
        var confirm = Choices(logins.Concat(["device", "recovery"]));
        var words = PrivateField(1024);
        var recovery = Field("Recovery words", words);
        var confirmation = Field("Confirm with a linked account, another device or recovery key", confirm);
        confirmation.IsVisible = logins.Count != 0;
        recovery.IsVisible = false;
        confirm.SelectionChanged += (_, _) => recovery.IsVisible = confirm.SelectedItem as string == "recovery";
        if (!await AskAsync(view, "Link sign-in method", "Continue", Label(Server.Url), Field("New sign-in method", method), confirmation, recovery)) return;
        var selected = Selected(method);
        var verify = confirmation.IsVisible ? Selected(confirm) : null;
        try
        {
            var result = await WithSignInAsync(view, view.Token, async (panel, ct) =>
            {
                var previous = verify is null ? null : await CodeAsync(panel, new(epoch, verify, null, Server.Id, FleetSignInPurposes.Confirm), ct);
                var key = verify == "recovery" ? Required(words) : null;
                var handle = await CodeAsync(panel, new(epoch, selected, null, Server.Id, FleetSignInPurposes.Link, verify, previous, key), ct);
                return await service.LinkSignInAsync(new(epoch, Server.Id, selected, handle, verify, previous, key), ct);
            });
            Check(result.Status);
        }
        finally { words.Text = ""; }
    }
}
