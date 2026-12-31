using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Native;

internal sealed partial class RemoteWindow
{
    private MachinePairLinkRequest? _preview;
    private ThisComputerView? _local;
    private string? _link;

    private void PreviewClick(object? sender, RoutedEventArgs e)
    {
        var request = new MachinePairLinkRequest(Epoch, PairLink.Text?.Trim() ?? "");
        var preview = Service.PreviewPairing(request);
        Preview.IsVisible = preview.Status == "ok";
        _preview = Preview.IsVisible ? request : null;
        Notice.Text = !Preview.IsVisible ? Failure(preview.Status) : preview.AlreadyPaired ? "This machine is already paired." : "";
        Partner.Text = preview.Name;
        Address.Text = $"{string.Join(", ", preview.Addresses)} · Expires {LocalTime(preview.ExpiresAt)}";
        Words.Text = preview.Words;
        BothWays.IsChecked = false;
        BothWays.IsVisible = preview.BothWays;
    }

    private static string LocalTime(string? value) => DateTimeOffset.TryParse(value, out var time) ? time.ToLocalTime().ToString("g") : "";

    private void PairClick(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        if (_preview is not { } link || link.Link != PairLink.Text?.Trim()) return;
        var both = BothWays.IsVisible && BothWays.IsChecked == true;
        Notice.Text = "Pairing…";
        var result = await Service.PairAsync(link with { BothWays = both }, Token);
        if (result.Status != "ok") { Notice.Text = Failure(result.Status); return; }
        PairLink.Text = "";
        Preview.IsVisible = false;
        _preview = null;
        Notice.Text = both && !result.BothWays ? "Paired in one direction only." : "Machine paired.";
        Sections.SelectedIndex = 0;
        Reload(HasDraft ? null : result.Machine?.Id);
        ReloadLocal();
    });

    private void ForgetClick(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        if (_machine is not { } host || !await ConfirmAsync($"Forget {host.Machine.Name}? Sessions stay on that machine.", "Forget")) return;
        var result = await Service.ForgetAsync(new(Epoch, host.Machine.DeviceId), Token);
        Notice.Text = result.Status == "ok" ? "Machine forgotten." : Failure(result.Status);
        Reload();
    });

    private void ReloadLocal(ThisComputerView? state = null)
    {
        var local = _local = state ?? Service.ThisComputer(new(Epoch));
        if (local.Status != "ok") Notice.Text = Failure(local.Status);
        VisibilityAction.Content = local.Visible ? "Stop listening" : "Start listening";
        Reciprocal.Content = local.PairBothWays ? "Offer one-way pairing" : "Offer pairing both ways";
        Reciprocal.IsVisible = MakeLink.IsVisible = local.Listening;
        if (!local.Listening) { LinkPanel.IsVisible = false; _link = null; }
        LocalInfo.Text = local.Listening
            ? $"{local.Name} · Listening on port {local.Port} · {string.Join(", ", local.Addresses)}"
            : local.Problem ?? "Not listening";
        Devices.Children.Clear();
        foreach (var device in local.Devices.Where(d => d.RevokedAt is null))
        {
            var controls = new WrapPanel();
            foreach (var permission in new[] { "view", "drive", "start", "move" })
            {
                var check = new CheckBox { Content = permission, IsChecked = device.Permissions.Contains(permission), Margin = new Thickness(0, 0, 12, 0) };
                check.Click += (_, _) =>
                {
                    var updated = Service.SetThisComputerDevicePermission(new(Epoch, device.Id, permission, check.IsChecked == true));
                    ReloadLocal(updated);
                };
                controls.Children.Add(check);
            }
            var revoke = new Button { Content = "Revoke access" };
            revoke.Click += (_, _) => _ = RunAsync(async () =>
            {
                if (await ConfirmAsync($"Disconnect {device.Name} and block its access to this computer?", "Revoke"))
                    ReloadLocal(await Service.RevokeThisComputerDeviceAsync(new(Epoch, device.Id)));
            });
            controls.Children.Add(revoke);
            Devices.Children.Add(Card(device.Name, device.Fingerprint, controls));
        }
        if (Devices.Children.Count == 0) Devices.Children.Add(new TextBlock { Text = "No paired devices", Classes = { "muted" } });
    }

    private void VisibilityClick(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        if (_local is { } local) ReloadLocal(await Service.SetVisibleAsync(new(Epoch, !local.Visible), Token));
    });

    private void ReciprocalClick(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        if (_local is { } local) ReloadLocal(await Service.SetPairBothWaysAsync(new(Epoch, !local.PairBothWays), Token));
    });

    private void MakeLinkClick(object? sender, RoutedEventArgs e) => _ = RunAsync(() =>
    {
        var result = Service.CreatePairingLink(new(Epoch));
        if (result.Link is not { } link) { Notice.Text = Failure(result.Status); return Task.CompletedTask; }
        _link = link;
        LinkInfo.Text = $"{result.Words} · Expires {LocalTime(result.ExpiresAt)}";
        LinkPanel.IsVisible = true;
        _ = TrackAsync(ObserveLinkAsync(link));
        return Task.CompletedTask;
    });

    private async Task ObserveLinkAsync(string link)
    {
        try
        {
            var result = await Service.WaitPairingAsync(new(Epoch), Token);
            if (_link != link || Token.IsCancellationRequested) return;
            _link = null;
            LinkPanel.IsVisible = false;
            Notice.Text = result.Status == "redeemed" ? $"Paired with {result.DeviceName}." : $"Pairing link {result.Status}.";
            ReloadLocal();
        }
        catch (Exception) when (Token.IsCancellationRequested) { }
        catch (Exception) { Notice.Text = "Could not check the pairing link."; }
    }

    private void CopyClick(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        if (_link is not null && Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(_link);
            Notice.Text = "Private link copied. Only share it with a computer you trust.";
        }
    });

    private void JoinClick(object? sender, RoutedEventArgs e) => ConnectServer(NativeServerAdmin.ConnectMode.Enrollment);
    private void SetupClick(object? sender, RoutedEventArgs e) => ConnectServer(NativeServerAdmin.ConnectMode.Setup);
    private void RecoverClick(object? sender, RoutedEventArgs e) => ConnectServer(NativeServerAdmin.ConnectMode.Recover);
    private void SignInClick(object? sender, RoutedEventArgs e) => ConnectServer(NativeServerAdmin.ConnectMode.SignIn);

    private void ConnectServer(NativeServerAdmin.ConnectMode mode) => _ = RunAsync(async () =>
    {
        var address = ServerUrl.Text?.Trim() ?? "";
        var token = mode == NativeServerAdmin.ConnectMode.Enrollment ? Enrollment.Text?.Trim() : null;
        Enrollment.Text = "";
        Notice.Text = "";
        var admin = new NativeServerAdmin(_remote.Servers, Epoch);
        try
        {
            if (await admin.ConnectAsync(this, address, mode, token, Token) is { } message)
            {
                Notice.Text = message;
                await ReloadServersAsync();
            }
        }
        catch (NativeServerException error) { Notice.Text = error.Message; }
    });

    private async Task ReloadServersAsync()
    {
        var status = await _remote.Servers.StatusAsync(new(Epoch), Token);
        if (status.Status != "ok") { Notice.Text = Failure(status.Status); return; }
        ServerIdentity.Text = status.Words is null ? "No servers linked." : $"Device identity · {status.Words}";
        Servers.Children.Clear();
        foreach (var server in status.Servers)
        {
            var directory = _remote.Servers.Directory(new(Epoch, server.Id));
            var body = new StackPanel { Spacing = 8 };
            if (server.Stop is { } stop) body.Children.Add(NativeServerAdmin.Label($"Work stopped · {stop.Scope} · {stop.Reason}"));
            if (server.Connection == "pending") body.Children.Add(NativeServerAdmin.Label($"Compare these words on the approving computer · {status.Words}"));
            var admin = new NativeServerAdmin(_remote.Servers, Epoch, server);
            var menu = new WrapPanel();
            foreach (var section in NativeServerAdmin.Sections(server))
            {
                var button = new Button { Content = section, Margin = new Thickness(0, 0, 7, 7) };
                button.Click += (_, _) => _ = RunAsync(async () =>
                {
                    await admin.CreateWindow(section).ShowDialog(this);
                    if (!Token.IsCancellationRequested) await ReloadServersAsync();
                });
                menu.Children.Add(button);
            }
            body.Children.Add(menu);
            foreach (var machine in directory.Machines)
            {
                var label = $"{machine.Name} · {(machine.Online ? "online" : "offline")} · {machine.Sessions} sessions";
                var open = new Button { Content = label, IsEnabled = !machine.IsThisComputer && machine.IsReachable };
                open.Click += (_, _) => { Reload(machine.Id); Sections.SelectedIndex = 0; };
                body.Children.Add(open);
            }
            var leave = new Button { Content = "Leave server" };
            leave.Click += (_, _) => _ = RunAsync(async () =>
            {
                if (!await ConfirmAsync($"Leave {server.Organization ?? server.Url} and unlink its spaces?", "Leave")) return;
                var result = await _remote.Servers.LeaveAsync(new(Epoch, server.Id), Token);
                Notice.Text = result.Status switch
                {
                    "ok" => "Server unlinked.",
                    "left_unreachable" => "Unlinked locally. The server was unreachable and still holds this device.",
                    _ => Failure(result.Status),
                };
                await ReloadServersAsync();
            });
            body.Children.Add(leave);
            Servers.Children.Add(Card(server.Organization ?? server.Url, $"{server.Link} · {server.Connection} · {server.Url}", body));
        }
    }

    private static Border Card(string title, string detail, Control content) => new()
    {
        Classes = { "panel" }, Padding = new Thickness(16),
        Child = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = detail, Classes = { "muted" }, TextWrapping = TextWrapping.Wrap },
                content,
            },
        },
    };

    private Task<bool> ConfirmAsync(string message, string action)
    {
        var dialog = new Window
        {
            Title = action, Width = 410, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var confirm = new Button { Content = action, Classes = { "accent" } };
        cancel.Click += (_, _) => dialog.Close(false);
        confirm.Click += (_, _) => dialog.Close(true);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { cancel, confirm } };
        dialog.Content = Card(message, "This action takes effect immediately.", buttons);
        return dialog.ShowDialog<bool>(this);
    }
}
