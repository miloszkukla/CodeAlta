using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Native;

internal sealed class NativeServerException(string message) : InvalidOperationException(message);

/// <summary>One instance per linked server. Every command uses the link captured by the card that opened it.</summary>
internal sealed partial class NativeServerAdmin(FleetServerService service, string epoch, FleetServerView? server = null)
{
    internal enum ConnectMode { Enrollment, Setup, Recover, SignIn }

    private FleetServerView Server => server ?? throw new NativeServerException("Select a server first.");
    private FleetServerLinkRequest Link => new(epoch, Server.Id);

    internal static IEnumerable<string> Sections(FleetServerView target)
    {
        if (target.Link != "approved" || target.Connection == "revoked") yield break;
        yield return "Spaces";
        if (!target.Controller) yield break;
        yield return "Sign-in & recovery";
        yield return "Devices";
        yield return "People & access";
        yield return "Grants & identities";
        yield return "Ownership";
        yield return "Statistics";
        yield return "Environments";
        yield return "Policies";
        yield return "Budgets";
        yield return "Secrets & approvals";
        yield return "Audit";
        yield return "Updates";
        yield return "Telemetry";
    }

    internal LibraryWindow CreateWindow(string section)
    {
        if (!Sections(Server).Contains(section)) throw new NativeServerException("This server link does not support that action.");
        Func<CancellationToken, Task<IReadOnlyList<LibraryEntry>>> load = section switch
        {
            "Spaces" => SpacesAsync,
            "Sign-in & recovery" => AccountsAsync,
            "Devices" => DevicesAsync,
            "People & access" => PeopleAsync,
            "Grants & identities" => GrantsAsync,
            "Ownership" => OwnershipAsync,
            "Statistics" => StatisticsAsync,
            "Environments" => EnvironmentsAsync,
            "Policies" => PoliciesAsync,
            "Budgets" => BudgetsAsync,
            "Secrets & approvals" => SecretsAsync,
            "Audit" => AuditAsync,
            "Updates" => UpdatesAsync,
            "Telemetry" => TelemetryAsync,
            _ => throw new ArgumentOutOfRangeException(nameof(section)),
        };
        var dialog = new LibraryWindow($"{section} · {Server.Organization ?? Server.Url}", "No entries available.", load);
        if (section == "Statistics") dialog.Command("Dates & grouping…", FilterStatisticsAsync);
        if (section == "Devices") dialog.Command("New enrollment token…", EnrollmentAsync);
        if (section == "Audit")
        {
            _before = null;
            dialog.Command("Newest", _ => { _before = null; return Task.CompletedTask; });
            dialog.Command("Older", _ => { _before = _next ?? throw new NativeServerException("No earlier entries."); return Task.CompletedTask; });
            dialog.Command("Verify log", VerifyAuditAsync);
            dialog.Command("Export…", ExportAuditAsync);
        }
        return dialog;
    }

    // Server errors can include the submitted address or credential. Only display known statuses.
    internal static void Check(string status)
    {
        if (status == "ok") return;
        throw new NativeServerException(status switch
        {
            "no_machine" => "No eligible machine was found for this action.",
            "duplicate_secret" or "secret.exists" => "That secret already exists in this scope. Refresh and use Rotate to retain machine copies and the Host only setting.",
            "provider_creation_unsupported" => "Update CodeAlta Server to create shared providers safely. No existing provider was changed.",
            "duplicate_provider" => "That provider ID is already in use. Refresh and choose a different ID.",
            "keys_unavailable" => "This computer cannot confirm these keys. Refresh and verify the owner and grant.",
            "statistics.invalid" => "Choose a shorter date range and check the grouping.",
            "invalid_url" => "Enter an HTTP or HTTPS server address. Preserve any supplied certificate pin.",
            "invalid_request" => "Check the required fields and try again.",
            "forbidden" or "not_allowed" => "Your account cannot perform this action on this server.",
            "already_linked" => "This computer is already linked to that server.",
            "not_found" or "conflict" or "stale_epoch" => "The selection has changed. Close this window and refresh.",
            "sign_in.confirmation_required" => "Sign in again with an existing account to continue.",
            "sign_in.first_way_in_expired" => "Link a sign-in method from a recently approved computer first.",
            "sign_in.last_way_in" => "Create a recovery key or link another sign-in method first.",
            "sign_in.cancelled" or "cancelled" => "Sign-in canceled.",
            "sign_in.sso_required" => "The organization requires single sign-on.",
            "sign_in.browser" => "The browser could not be opened.",
            "sign_in.not_linked" => "Link this account from an approved computer first.",
            "sign_in.denied" or "sign_in.identity_not_allowed" => "This account was refused by the provider or organization.",
            "sign_in.timeout" or "sign_in.expired" => "The sign-in expired. Start again.",
            "recovery.unknown_word" => "The recovery key contains an unrecognized word. Check the original key.",
            "unreachable" or "offline" => "Server unreachable. Check the connection and refresh.",
            _ when status is { Length: > 0 and <= 72 } && status.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.') =>
                $"The server operation failed ({status.Replace('_', ' ')}). Refresh and try again.",
            _ => "The server operation failed. Refresh and try again.",
        });
    }

    private static LibraryEntry Row(string title, string subtitle, string detail, params LibraryAction[] actions) =>
        new(title, subtitle, _ => Task.FromResult(detail), actions);

    internal static TextBlock Label(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };

    private static StackPanel Field(string title, Control value)
    {
        AutomationProperties.SetName(value, title);
        return new() { Spacing = 5, Children = { Label(title), value } };
    }

    internal static TextBox PrivateField(int limit = 2048) => new() { PasswordChar = '●', IsUndoEnabled = false, MaxLength = limit };

    private static ComboBox Choices(IEnumerable<string> items, string? selected = null)
    {
        var labels = items.ToArray();
        return new() { ItemsSource = labels, SelectedIndex = selected is null ? 0 : Array.IndexOf(labels, selected),
            HorizontalAlignment = HorizontalAlignment.Stretch };
    }

    private static string Selected(ComboBox box) => box.SelectedItem as string ?? throw new NativeServerException("Choose a value first.");
    private static string? Value(TextBox box) => string.IsNullOrWhiteSpace(box.Text) ? null : box.Text.Trim();
    private static string Required(TextBox box) => Value(box) ?? throw new NativeServerException("Complete the required fields.");

    private static Task<bool> AskAsync(Window owner, string title, string action, params Control[] content)
    {
        var form = new StackPanel { Spacing = 12 };
        foreach (var control in content) form.Children.Add(control);
        return LibraryWindow.AskAsync(owner, title, new ScrollViewer { MaxHeight = 440, Content = form }, action);
    }

    private Task<bool> ReviewAsync(Window owner, string title, string action, params string[] lines) =>
        AskAsync(owner, title, action, Label(Server.Url), Label(string.Join("\n\n", lines)));

    private static async Task ShowSecretAsync(Window owner, string title, string info, string secret)
    {
        // Keep a one-time credential out of the list, Markdown renderer and notification text.
        var value = PrivateField(Math.Max(2048, secret.Length));
        value.Text = secret;
        value.IsReadOnly = true;
        value.TextWrapping = TextWrapping.Wrap;
        var reveal = new CheckBox { Content = "Show private value" };
        reveal.IsCheckedChanged += (_, _) => value.PasswordChar = reveal.IsChecked == true ? '\0' : '●';
        var copy = new Button { Content = "Copy private value" };
        copy.Click += async (_, _) =>
        {
            try
            {
                if (owner.Clipboard is not { } clipboard) throw new InvalidOperationException();
                await clipboard.SetTextAsync(secret);
                copy.Content = "Copied";
            }
            catch (Exception) { copy.Content = "Could not copy. Reveal and save manually."; }
        };
        var done = new Button { Content = "I saved it", Classes = { "accent" }, HorizontalAlignment = HorizontalAlignment.Right };
        var window = new Window
        {
            Title = title, Width = 480, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel { Margin = new Thickness(22), Spacing = 14, Children =
            {
                Label(info), Label("Save this somewhere private now. CodeAlta will not show it again."), value, reveal, copy, done,
            } },
        };
        var saved = false;
        done.Click += (_, _) => { saved = true; window.Close(); };
        window.Closing += (_, e) => { if (!saved && owner is not RemoteWindow { ShuttingDown: true } && e.CloseReason == WindowCloseReason.WindowClosing) e.Cancel = true; };
        try { await window.ShowDialog(owner); }
        finally { value.Text = ""; }
    }
}
