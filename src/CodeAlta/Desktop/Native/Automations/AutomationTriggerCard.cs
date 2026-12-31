using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using CodeAlta.Automations;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Native;

internal sealed record AutomationTriggerType(string Key, string Label)
{
    public override string ToString() => Label;
}

/// <summary>One trigger editor. Scheduling and event rules belong to the same service that executes them.</summary>
internal sealed class AutomationTriggerCard : Border
{
    internal static readonly AutomationTriggerType[] Types =
    [
        new("daily", "Daily"), new("weekly", "Weekly"), new("hourly", "Hourly"), new("cron", "Cron expression"),
        new("issue", "Repository issue"), new("pull_request", "Pull request"), new("jira", "Issue tracker"),
        new("command", "Command"), new("jira_version", "Jira release"), new("jira_query", "Jira query"),
        new("slack", "Slack message"), new("incident_io", "incident.io"), new("webhook", "Webhook"),
    ];

    private readonly StackPanel _fields = new() { Spacing = 7 };
    private readonly Func<AutomationTriggerItem> _read;
    private readonly TextBox? _body;
    internal Button Preview { get; } = new() { Content = "Preview schedule" };
    internal Button Test { get; } = new() { Content = "Test connection" };
    internal Button Try { get; } = new() { Content = "Try with sample" };
    internal Button Remove { get; } = new() { Content = "Remove", Classes = { "flat" } };
    internal SelectableTextBlock Result { get; } = new() { TextWrapping = TextWrapping.Wrap, Classes = { "muted" } };
    internal bool Schedule { get; }
    internal string? Body => _body?.Text;
    internal AutomationTriggerItem Read() => _read();
    protected override Type StyleKeyOverride => typeof(Border);

    internal static AutomationTriggerItem Create(string type)
    {
        if (!AutomationTrigger.TryParseKind(type, out var kind))
            return new(type, 0, 1, [], [], null, "", "trusted", null, null) { Source = new([], "{}") };
        var trigger = new AutomationTrigger(kind) { Event = AutomationTrigger.Events(kind)[0] };
        return AutomationsService.Trigger(trigger) with
        {
            At = type is "weekly" or "daily" ? ["09:00"] : [],
            Days = type == "weekly" ? ["mon"] : [],
            Expression = type == "cron" ? "0 9 * * 1-5" : null,
        };
    }

    internal AutomationTriggerCard(AutomationTriggerItem item, AutomationTriggerTypeItem? source)
    {
        Classes.Add("panel");
        Padding = new Thickness(14);
        Child = _fields;
        var title = Types.FirstOrDefault(type => type.Key == item.Type)?.Label ?? source?.DisplayName ?? item.Type;
        var heading = new DockPanel();
        DockPanel.SetDock(Remove, Dock.Right);
        heading.Children.Add(Remove);
        heading.Children.Add(new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        _fields.Children.Add(heading);
        Schedule = item.Type is "daily" or "weekly" or "hourly" or "cron";
        _read = item.Type switch
        {
            "hourly" => Hourly(item),
            "daily" or "weekly" => Calendar(item),
            "cron" => Cron(item),
            "command" => Command(item),
            _ when item.Source is not null => Source(item, source),
            _ => Event(item),
        };
        if (item.Type == "webhook") _body = Input("Example JSON body for testing", null, multiline: true);
        if (Schedule || item.Integration is not null)
        {
            Preview.Content = Schedule ? "Preview schedule" : "Sample event";
            Test.IsVisible = Try.IsVisible = !Schedule;
            _fields.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { Preview, Test, Try } });
            _fields.Children.Add(Result);
        }
    }

    private void Hint(string text) => _fields.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Classes = { "muted" } });

    private TextBox Input(string label, string? text, bool multiline = false)
    {
        Hint(label);
        var box = new TextBox { Text = text, AcceptsReturn = multiline, TextWrapping = TextWrapping.Wrap, MinHeight = multiline ? 76 : 30 };
        AutomationProperties.SetName(box, label);
        _fields.Children.Add(box);
        return box;
    }

    private CheckBox Flag(string label, bool value)
    {
        var flag = new CheckBox { Content = label, IsChecked = value };
        _fields.Children.Add(flag);
        return flag;
    }

    private ComboBox Select(string label, IReadOnlyList<string> values, string value)
    {
        Hint(label);
        var choice = new ComboBox { ItemsSource = values, SelectedItem = values.Contains(value) ? value : values[0] };
        AutomationProperties.SetName(choice, label);
        _fields.Children.Add(choice);
        return choice;
    }

    private static string[] Values(TextBox box) => (box.Text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    private static int Number(TextBox field) => int.TryParse(field.Text, out var value) ? value : throw new FormatException("Enter a whole number for the hourly schedule.");

    private Func<AutomationTriggerItem> Hourly(AutomationTriggerItem item)
    {
        var hours = Input("Every 1–12 hours", item.Every.ToString());
        var minute = Input("At minute 0–59", item.Minute.ToString());
        return () => item with { Every = Number(hours), Minute = Number(minute) };
    }

    private Func<AutomationTriggerItem> Calendar(AutomationTriggerItem item)
    {
        var times = Input("Local times, separated by commas · 09:00, 17:30", string.Join(", ", item.At));
        if (item.Type == "daily") return () => item with { At = Values(times) };
        var days = new WrapPanel();
        var checks = new Dictionary<string, CheckBox>();
        foreach (var day in new[] { "mon", "tue", "wed", "thu", "fri", "sat", "sun" })
        {
            var check = new CheckBox { Content = char.ToUpperInvariant(day[0]) + day[1..], IsChecked = item.Days.Contains(day), Margin = new Thickness(0, 0, 8, 0) };
            days.Children.Add(check);
            checks.Add(day, check);
        }
        _fields.Children.Add(days);
        return () => item with { At = Values(times), Days = [.. checks.Where(d => d.Value.IsChecked == true).Select(d => d.Key)] };
    }

    private Func<AutomationTriggerItem> Cron(AutomationTriggerItem item)
    {
        var expression = Input("Minute  ·  hour  ·  day of month  ·  month  ·  day of week", item.Expression);
        return () => item with { Expression = expression.Text };
    }

    private Func<AutomationTriggerItem> Command(AutomationTriggerItem item)
    {
        var command = Input("Command to keep running", item.Command, true);
        var folder = Input("Working folder relative to the project", item.Folder);
        return () => item with { Command = command.Text, Folder = folder.Text };
    }

    private Func<AutomationTriggerItem> Source(AutomationTriggerItem item, AutomationTriggerTypeItem? source)
    {
        if (source is not null)
        {
            if (source.Description is { } description) Hint(description);
            Hint(string.Join("   ", source.Events.Select(e => $"{e.Id} · {e.Label}")));
            foreach (var field in source.Fields)
                Hint($"{field.Label} · {field.Id} ({field.Kind}){(field.Required ? " · required" : "")}");
        }
        var events = Input("Event IDs, separated by commas", string.Join(", ", item.Source!.On));
        var settings = Input("Settings · JSON object with secret references only", item.Source.SettingsJson, true);
        return () => item with { Source = new(Values(events), settings.Text ?? "{}") };
    }

    private Func<AutomationTriggerItem> Event(AutomationTriggerItem item)
    {
        AutomationTrigger.TryParseKind(item.Type, out var kind);
        var events = AutomationTrigger.Events(kind);
        var action = Select("Start on", events, item.Event);
        if (item.Integration is { } integration)
        {
            var read = Integration(item.Type, integration);
            return () => item with { Event = (string)action.SelectedItem!, Integration = read() };
        }
        var authors = item.Type == "jira" ? null : Select("Authors", ["trusted", "anyone"], item.Authors);
        var label = item.Type == "jira" ? null : Input("Label for labeled or ready events", item.Label);
        return () => item with { Event = (string)action.SelectedItem!, Authors = authors?.SelectedItem as string ?? item.Authors, Label = label?.Text };
    }

    private Func<AutomationIntegrationItem> Integration(string type, AutomationIntegrationItem item)
    {
        Hint("Use secret references such as ${secret:TOKEN} for credentials.");
        var edits = new List<Func<AutomationIntegrationItem, AutomationIntegrationItem>>();
        void Field(string name, string? initial, Func<AutomationIntegrationItem, string?, AutomationIntegrationItem> apply)
        {
            var box = Input(name, initial);
            edits.Add(i => apply(i, string.IsNullOrWhiteSpace(box.Text) ? null : box.Text.Trim()));
        }
        if (type is "jira_version" or "jira_query")
        {
            Field("Jira site", item.Site, (i, v) => i with { Site = v });
            Field("Account email", item.Email, (i, v) => i with { Email = v });
            Field("Token reference", item.Token, (i, v) => i with { Token = v });
            if (type == "jira_version") Field("Project key", item.JiraProject, (i, v) => i with { JiraProject = v });
            else Field("JQL query", item.Query, (i, v) => i with { Query = v });
        }
        if (type == "slack")
        {
            Field("App token reference", item.AppToken, (i, v) => i with { AppToken = v });
            Field("Bot token reference", item.BotToken, (i, v) => i with { BotToken = v });
            Field("Channel ID", item.Channel, (i, v) => i with { Channel = v });
            Field("Filter text", item.Match, (i, v) => i with { Match = v });
            var threads = Flag("Include thread replies", item.Threads);
            edits.Add(i => i with { Threads = threads.IsChecked == true });
        }
        if (type is "incident_io" or "webhook")
        {
            Field("Server hook ID", item.Hook, (i, v) => i with { Hook = v });
            Field("Signing secret reference", item.Secret, (i, v) => i with { Secret = v });
            if (type == "incident_io") Field("API key reference", item.ApiKey, (i, v) => i with { ApiKey = v });
            else
            {
                var signature = Select("Signature", ["standard", "github", "hmac_sha256"], item.Signature ?? "standard");
                edits.Add(i => i with { Signature = signature.SelectedItem as string });
                Field("Signature header", item.SignatureHeader, (i, v) => i with { SignatureHeader = v });
                var fields = Input("JSON pointers, separated by commas", string.Join(", ", item.Fields));
                edits.Add(i => i with { Fields = Values(fields) });
            }
        }
        if (type is "slack" or "incident_io" or "jira_query")
        {
            var reply = Flag("Post the answer back to the source", item.Reply);
            edits.Add(i => i with { Reply = reply.IsChecked == true });
        }
        return () => edits.Aggregate(item, (value, apply) => apply(value));
    }
}
