using Avalonia.Controls;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Native;

internal sealed partial class NativeServerAdmin
{
    internal static bool MayApprove(FleetDeviceView device) =>
        device.Status == "pending" && device.Kind is ("node" or "controller") && !string.IsNullOrWhiteSpace(device.Words);

    private async Task<IReadOnlyList<LibraryEntry>> DevicesAsync(CancellationToken token)
    {
        var result = await service.DevicesAsync(Link, token);
        Check(result.Status);
        var rows = new List<LibraryEntry>();
        if (result.SkippedEntries > 0) rows.Add(Row("Incomplete device list", $"{result.SkippedEntries} skipped", "Update CodeAlta to read all device entries."));
        foreach (var device in result.Devices)
        {
            var actions = new List<LibraryAction>();
            if (MayApprove(device)) actions.Add(new("Compare words…", async owner =>
            {
                if (!await ReviewAsync(owner, "Approve device", "Words match · Approve",
                    $"Confirm {device.Name} is a {device.Kind} and shows exactly these words.", device.Words,
                    device.Kind == "controller" ? "This computer can approve other devices." : "This machine can run sessions.")) return;
                await ConfirmIdentityAsync(owner, (method, handle, ct) => service.ApproveAsync(
                    new(epoch, Server.Id, device.Id, device.Words, device.Kind, method, handle), ct), r => r.Status);
            }));
            if (device.Status == "pending" || device is { Status: "approved", Kind: "node" })
            {
                var action = device.Status == "pending" ? "Refuse" : "Revoke";
                actions.Add(new(action + "…", async view =>
                {
                    if (await ReviewAsync(view, action + " device", action, $"{device.Name} · {device.Kind}", device.Words, "This device will lose access."))
                        Check((await service.RevokeAsync(new(epoch, Server.Id, device.Id), view.Token)).Status);
                }));
            }
            rows.Add(Row(device.Name, $"{device.Kind} · {device.Status} · {(device.Online ? "online" : "offline")}",
                $"{device.Words}\n\nRegistered {device.CreatedAt}\n\n{device.Id}", [.. actions]));
        }
        return rows;
    }

    private async Task EnrollmentAsync(LibraryWindow view)
    {
        var label = new TextBox { MaxLength = 128 };
        var lifetime = new NumericUpDown { Minimum = 1, Maximum = 24, Increment = 1, Value = 1 };
        if (!await AskAsync(view, "Enroll a machine", "Create token", Label(Server.Url), Field("Label (optional)", label),
            Field("Expires in hours (1–24)", lifetime), Label("Only share the token with the intended device."))) return;
        if (lifetime.Value is not { } hours || hours != decimal.Truncate(hours)) throw new NativeServerException("Choose a whole number of hours.");
        var result = await service.CreateTokenAsync(new(epoch, Server.Id, (int)hours, Value(label)), view.Token);
        Check(result.Status);
        if (result.Token is { } code) await ShowSecretAsync(view, "Enrollment token", $"{Server.ShareUrl ?? Server.Url}\nExpires {result.ExpiresAt}", code);
    }

    private async Task<IReadOnlyList<LibraryEntry>> SpacesAsync(CancellationToken token)
    {
        if (service.Spaces is not { } catalog) throw new NativeServerException("Spaces are unavailable.");
        var status = await service.StatusAsync(new(epoch), token);
        Check(status.Status);
        var spaces = await catalog.LoadAsync(token);
        return spaces.Select(space =>
        {
            var current = status.Servers.FirstOrDefault(s => s.Spaces.Contains(space.Id));
            var linked = current?.Id == Server.Id;
            var action = linked ? "Unlink" : "Link";
            var detail = linked ? $"Unlink {space.Name} to stop publishing session information."
                : $"Link {space.Name} to publish session states and counts. Session content stays on its machine.";
            if (current is not null && !linked) detail += $"\n\nThis will replace the link to {current.Url}.";
            return Row(space.Name, linked ? "Linked" : "Not linked", detail, new LibraryAction(action + "…", async view =>
            {
                if (!await ReviewAsync(view, $"{action} space", action, detail)) return;
                var fresh = await service.StatusAsync(new(epoch), view.Token);
                Check(fresh.Status);
                if (fresh.Servers.FirstOrDefault(s => s.Spaces.Contains(space.Id))?.Id != current?.Id)
                    throw new NativeServerException("This space’s server changed. Refresh first.");
                Check((await service.LinkSpaceAsync(new(epoch, space.Id, linked ? null : Server.Id), view.Token)).Status);
            }));
        }).ToArray();
    }
}
