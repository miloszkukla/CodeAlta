using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Native;

internal sealed partial class NativeExtensions
{
    private async Task EditServerAsync(LibraryWindow view, McpServerEntry? original)
    {
        var scope = Scope();
        if (original is not null)
        {
            scope.SelectedItem = original.Scope;
            scope.IsEnabled = false;
        }
        var editor = new ServerEditor(original, scope);
        var window = new Window
        {
            Title = original is null ? "New MCP server" : $"Edit {original.Key}",
            Width = 540, Height = 680, MinWidth = 440, MinHeight = 400, WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var message = Label("");
        var save = new Button { Content = "Save", Classes = { "accent" } };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancel, save } };
        var scroll = new ScrollViewer { Content = editor.Fields };
        Grid.SetRow(message, 1);
        Grid.SetRow(buttons, 2);
        window.Content = new Grid { Margin = new Thickness(18), RowDefinitions = new RowDefinitions("*,Auto,Auto"), RowSpacing = 10,
            Children = { scroll, message, buttons } };
        cancel.Click += (_, _) => window.Close();
        window.Closing += (_, e) => { if (!save.IsEnabled && e.CloseReason == WindowCloseReason.WindowClosing) e.Cancel = true; };
        save.Click += async (_, _) =>
        {
            if (!save.IsEnabled) return;
            save.IsEnabled = cancel.IsEnabled = scroll.IsEnabled = false;
            try
            {
                var response = await _mcp.SaveAsync(new(_epoch, _project?.Id, scope.SelectedItem as string, original?.Key,
                    original?.Scope, editor.Read(), original?.Origin), view.Token);
                Check(response.Status, response.Message);
            }
            catch (Exception ex)
            {
                message.Text = ex is InvalidOperationException ? ex.Message : "Could not save this server.";
                return;
            }
            finally { save.IsEnabled = cancel.IsEnabled = scroll.IsEnabled = true; }
            window.Close();
        };
        await window.ShowDialog(view);
    }

    /// <summary>Keeps each argument distinct and round-trips hidden header and environment values by name.</summary>
    internal sealed class ServerEditor
    {
        private readonly CheckBox _enabled = new() { Content = "Enabled" };
        private readonly TextBox _key = new(), _url = new(), _command = new(), _directory = new();
        private readonly ComboBox _transport;
        private readonly List<TextBox> _arguments = [];
        private readonly List<(TextBox Name, TextBox Value, bool Existing, bool Http)> _values = [];
        internal StackPanel Fields { get; }

        internal ServerEditor(McpServerEntry? original, ComboBox scope)
        {
            _enabled.IsChecked = original?.Enabled ?? false;
            _enabled.IsEnabled = original?.DisabledByRepository is null && original?.Shadowed != true;
            _key.Text = original?.Key;
            _key.IsReadOnly = original is not null;
            _transport = Choices(["Stdio", "Http"], original?.Transport ?? "Stdio");
            _transport.IsEnabled = original is null;
            _command.Text = original?.Command;
            _directory.Text = original?.WorkingDirectory;
            _url.Text = original?.Url;
            var arguments = new StackPanel { Spacing = 5 };
            var headers = new StackPanel { Spacing = 5 };
            var environment = new StackPanel { Spacing = 5 };
            var addArgument = new Button { Content = "Add argument" };
            var addValue = new Button();
            void AddArgument(string text)
            {
                var arg = new TextBox { Text = text };
                AutomationProperties.SetName(arg, "Command argument");
                _arguments.Add(arg);
                arguments.Children.Add(Removable(arguments, arg, () => _arguments.Remove(arg)));
            }
            void AddValue(string? stored)
            {
                var name = new TextBox { Text = stored, IsReadOnly = stored is not null, PlaceholderText = "Name" };
                var value = new TextBox { PasswordChar = '●', PlaceholderText = stored is null ? "Value" : "Unchanged" };
                AutomationProperties.SetName(name, "Variable or header name");
                AutomationProperties.SetName(value, "Value");
                var pair = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 6, Children = { name, value } };
                Grid.SetColumn(value, 1);
                var fields = (name, value, stored is not null, IsHttp);
                var values = IsHttp ? headers : environment;
                _values.Add(fields);
                values.Children.Add(Removable(values, pair, () => _values.Remove(fields)));
            }
            addArgument.Click += (_, _) => AddArgument("");
            addValue.Click += (_, _) => AddValue(null);
            if (original is not null)
            {
                foreach (var arg in original.Arguments) AddArgument(arg);
                foreach (var item in original.Transport == "Http" ? original.Headers : original.Environment) AddValue(item.Name);
            }
            var stdio = new StackPanel { Spacing = 8, Children = { Field("Command", _command), arguments, addArgument, Field("Working directory", _directory) } };
            var http = Field("Server URL", _url);
            void ShowTransport()
            {
                http.IsVisible = headers.IsVisible = IsHttp;
                stdio.IsVisible = environment.IsVisible = !IsHttp;
                addValue.Content = IsHttp ? "Add header" : "Add environment variable";
            }
            _transport.SelectionChanged += (_, _) => ShowTransport();
            ShowTransport();
            Fields = new StackPanel
            {
                Spacing = 10, Children =
                {
                    Field("Server key", _key), Field("Scope", scope), Field("Transport", _transport), http, stdio,
                    headers, environment, addValue, _enabled,
                    Label("Leave existing masked values blank to keep them. New values are stored in the configuration file. Avoid secrets in project files."),
                    Label("Use only trusted servers. An enabled server may run commands or send credentials to a remote service."),
                },
            };
        }

        private bool IsHttp => _transport.SelectedItem as string == "Http";

        private static Grid Removable(StackPanel owner, Control content, Action remove)
        {
            var button = new Button { Content = "Remove" };
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6, Children = { content, button } };
            Grid.SetColumn(button, 1);
            button.Click += (_, _) => { remove(); owner.Children.Remove(grid); };
            return grid;
        }

        internal McpServerEdit Read()
        {
            var values = _values.Where(v => v.Http == IsHttp).Select(v => new McpServerValueEdit(v.Name.Text,
                v.Existing && string.IsNullOrEmpty(v.Value.Text) ? null : v.Value.Text ?? "")).ToArray();
            return new(_key.Text, _transport.SelectedItem as string, IsHttp ? null : _command.Text,
                IsHttp ? null : _arguments.Select(arg => arg.Text ?? "").ToArray(), IsHttp ? null : _directory.Text,
                IsHttp ? _url.Text : null, IsHttp ? null : values, IsHttp ? values : null, _enabled.IsChecked == true);
        }
    }
}
