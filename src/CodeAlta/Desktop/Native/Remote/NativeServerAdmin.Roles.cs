using System.Globalization;
using Avalonia.Controls;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Native;

internal sealed partial class NativeServerAdmin
{
    private static readonly string[] CompanyRoles = ["member", "guest", "auditor", "admin"];

    internal static void VerifyRoleSettings(string claim, FleetSignInGroupRoleView[] groups, string fallback)
    {
        if (claim.Length is 0 or > 64 || claim.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.' or ':' or '/')))
            throw new NativeServerException("Use a valid groups claim, such as groups.");
        if (groups.Length > 200 || groups.Any(g => string.IsNullOrWhiteSpace(g.Group) || g.Group.Length > 256 ||
            g.Group.Any(char.IsControl) || !CompanyRoles.Contains(g.Role)) || (!CompanyRoles.Contains(fallback) && fallback != "refuse"))
            throw new NativeServerException("Use up to 200 named groups and select a valid role for each.");
        if (groups.Select(g => g.Group.Trim()).Distinct(StringComparer.Ordinal).Count() != groups.Length)
            throw new NativeServerException("Each group can have only one role.");
        if (fallback == "refuse" && groups.Length == 0)
            throw new NativeServerException("Add at least one group before refusing sign-in to everyone else.");
    }

    internal static int? RedirectPortChange(string? text, int? previous)
    {
        var port = 0;
        if (!string.IsNullOrWhiteSpace(text) && (!int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out port) ||
            port is < 1024 or > 65535))
            throw new NativeServerException("Enter a redirect port from 1024 to 65535 or leave the field blank for automatic selection.");
        return port == (previous ?? 0) ? null : port;
    }

    internal sealed class CompanyRoleEditor
    {
        private readonly TextBox _claim, _port;
        private readonly ComboBox _fallback;
        private readonly StackPanel _groups = new() { Spacing = 8 };
        private readonly List<(TextBox Group, ComboBox Role)> _rows = [];
        internal StackPanel Content { get; }

        internal CompanyRoleEditor(FleetSignInSettingsView settings)
        {
            _claim = new() { Text = settings.GroupsClaim, MaxLength = 64 };
            _port = new() { Text = settings.RedirectPort?.ToString(CultureInfo.InvariantCulture), MaxLength = 5 };
            _fallback = Choices([.. CompanyRoles, "refuse"], settings.NewPersonRole ?? "member");
            var add = new Button { Content = "Add group" };
            add.Click += (_, _) => AddGroup("", "member");
            foreach (var group in settings.GroupRoles) AddGroup(group.Group, group.Role);
            Content = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    Field("Local redirect port (blank for automatic)", _port), Field("Groups claim", _claim),
                    Label("Group IDs are case sensitive. Roles apply when people sign in through the company provider."),
                    _groups, add, Field("Role for new people or people outside these groups", _fallback),
                },
            };
        }

        private void AddGroup(string value, string role)
        {
            var id = new TextBox { Text = value, MaxLength = 256 };
            var grant = Choices(CompanyRoles, role);
            var remove = new Button { Content = "Remove" };
            var panel = new Grid { ColumnDefinitions = new("*,105,Auto"), ColumnSpacing = 6 };
            var group = Field("Group ID", id);
            var choice = Field("Role", grant);
            Grid.SetColumn(choice, 1);
            Grid.SetColumn(remove, 2);
            panel.Children.AddRange([group, choice, remove]);
            _groups.Children.Add(panel);
            _rows.Add((id, grant));
            remove.Click += (_, _) =>
            {
                _rows.Remove((id, grant));
                _groups.Children.Remove(panel);
            };
        }

        internal (string Claim, FleetSignInGroupRoleView[] Groups, string Fallback, int? PortChange) Read(int? previousPort)
        {
            var groups = _rows.Select(r => new FleetSignInGroupRoleView(Required(r.Group), Selected(r.Role))).ToArray();
            var fallback = Selected(_fallback);
            var claim = Value(_claim) ?? "groups";
            VerifyRoleSettings(claim, groups, fallback);
            return (claim, groups, fallback, RedirectPortChange(Value(_port), previousPort));
        }
    }
}
