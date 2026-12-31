using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using CodeAlta.Agent;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Native;

internal sealed partial class AutomationWindow
{
    private sealed record Choice(string? Key, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly List<AutomationTriggerCard> _cards = [];
    private IReadOnlyList<AutomationTriggerTypeItem> _sources = [];

    private void ConfigureEditor()
    {
        ActionKind.ItemsSource = new[] { "Prompt", "Library script with a model", "Direct script without a model" };
        Notifications.ItemsSource = new[] { "No notifications", "Only failures", "Every completed run" };
        _sources = _service.TriggerTypes(new(_epoch)).Types;
        TriggerType.ItemsSource = AutomationTriggerCard.Types.Concat(_sources.Select(s => new AutomationTriggerType(s.Type, s.DisplayName))).ToList();
        TriggerType.SelectedIndex = 0;
        ActionKind.SelectionChanged += (_, _) => UpdateFields();
        Project.SelectionChanged += (_, _) =>
        {
            if (_changing) return;
            Library.IsVisible = false;
            UpdateFields();
        };
        Library.SelectionChanged += (_, _) =>
        {
            if (Library.SelectedItem is Choice choice) Script.Text = choice.Key;
        };
        Provider.SelectionChanged += (_, _) =>
        {
            if (!_changing)
            {
                Model.Text = "";
                Effort.SelectedIndex = 0;
            }
            Model.ItemsSource = _workspace.Providers.FirstOrDefault(p => p.Key == Key(Provider))?.Models;
        };
        Pages.AddHandler(TextBox.TextChangedEvent, (_, _) => UpdateActions());
        Pages.AddHandler(ToggleButton.IsCheckedChangedEvent, (_, _) => UpdateActions());
        Pages.AddHandler(SelectingItemsControl.SelectionChangedEvent, (_, _) => UpdateActions());
    }

    private void UpdateFields()
    {
        PromptFields.IsVisible = ActionKind.SelectedIndex == 0;
        ScriptFields.IsVisible = !PromptFields.IsVisible;
        Writes.IsVisible = ActionKind.SelectedIndex == 2;
        Local.IsEnabled = Key(Project) is not null;
        if (!Local.IsEnabled) Local.IsChecked = false;
    }

    private static void Choices(ComboBox box, IEnumerable<Choice> choices, string? selected, string defaultLabel)
    {
        List<Choice> items = [new(null, defaultLabel), .. choices];
        if (selected is not null && !items.Any(i => i.Key == selected)) items.Add(new(selected, selected));
        box.ItemsSource = items;
        box.SelectedItem = items.First(i => i.Key == selected);
    }

    private static string? Key(ComboBox box) => (box.SelectedItem as Choice)?.Key;
    private static string? Value(TextBox box) => string.IsNullOrWhiteSpace(box.Text) ? null : box.Text.Trim();
    private static string[] Values(TextBox box)
        => box.Text?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? [];

    private void Edit(AutomationItem? item, bool duplicate = false)
    {
        _changing = true;
        _current = duplicate ? null : item;
        _initial = null;
        Entries.SelectedIndex = _snapshot?.Items.ToList().FindIndex(i => i.Id == _current?.Id) ?? -1;
        Heading.Text = _current?.Name ?? "New automation";
        Location.Text = _current?.File;
        Notice.Text = "";
        TaskName.Text = duplicate ? $"{item?.Name} copy" : item?.Name;
        var project = item is null ? _projectId : item.ProjectId;
        Choices(Project, _workspace.Projects.Select(p => new Choice(p.Id, p.Name)), project, "Chat without a project");
        Local.IsChecked = item?.StoreProjectId is not null && !duplicate;
        Enabled.IsChecked = !duplicate && (item?.Enabled ?? false);
        CatchUp.IsChecked = item?.CatchUp ?? false;
        ActionKind.SelectedIndex = item?.Script is null ? 0 : item.ScriptMode == "direct" ? 2 : 1;
        Prompt.Text = item?.Prompt;
        Script.Text = item?.Script;
        Arguments.Text = item?.ScriptArguments;
        Writes.IsChecked = item?.ScriptAccess == "write";
        Library.IsVisible = false;
        Choices(Provider, _workspace.Providers.Select(p => new Choice(p.Key, p.Name)), item?.Provider, "Default provider");
        Model.Text = item?.Model;
        Choices(Effort, Enum.GetNames<AgentReasoningEffort>().Select(e => new Choice(e, e)), item?.Effort, "Provider default");
        Tier.Text = item?.Tier;
        AgentName.Text = item?.Agent;
        SessionLabel.Text = item?.Label;
        Permission.Text = item?.PermissionMode;
        Sandbox.Text = item?.Sandbox;
        Review.IsChecked = item?.ReviewBeforeCommit;
        Children.IsChecked = item?.Options?.SubSessions ?? true;
        Confidential.IsChecked = item?.Options?.Private == true;
        ContextTokens.Text = item?.Options?.ContextSize?.ToString();
        FastMode.IsChecked = item?.Options?.FastMode;
        PlacementInfo.Text = "";
        Notifications.SelectedIndex = item?.Notify switch { "always" => 2, "failures" => 1, _ => 0 };
        Concurrency.Text = item?.MaxRuns?.ToString();
        Space.Text = item?.Space;
        Machine.Text = item?.RunsOn;
        Tags.Text = string.Join(", ", item?.RunsOnTags ?? []);
        Publish.Text = item?.PublishTo;
        Policy.Text = item?.Autonomy is { } policy ? JsonSerializer.Serialize(policy, DesktopJsonContext.Default.AutomationAutonomyItem) : null;
        _cards.Clear();
        Triggers.Children.Clear();
        foreach (var trigger in item?.Triggers ?? []) AddCard(trigger);
        UpdateFields();
        Pages.SelectedIndex = 0;
        _changing = false;
        _initial = duplicate ? "" : Fingerprint();
        ShowActivity();
        UpdateActions();
    }

    private string Fingerprint() => JsonSerializer.Serialize(ReadRequest(), DesktopJsonContext.Default.AutomationSaveRequest);

    private bool Dirty
    {
        get
        {
            if (_initial is null) return false;
            try { return Fingerprint() != _initial; }
            catch (Exception ex) when (ex is FormatException or JsonException) { return true; }
        }
    }

    private AutomationSaveRequest ReadRequest()
    {
        var project = Key(Project);
        int? maxRuns = null;
        if (Value(Concurrency) is { } value)
            maxRuns = int.TryParse(value, out var count) && count > 0 ? count : throw new FormatException("Enter a positive number of simultaneous runs.");
        var script = ActionKind.SelectedIndex > 0;
        var direct = ActionKind.SelectedIndex == 2;
        int? context = null;
        if (Value(ContextTokens) is { } size)
            context = int.TryParse(size, out var actual) && actual > 0 ? actual : throw new FormatException("Enter a positive context size in tokens.");
        var input = new AutomationInput(_current?.Id, TaskName.Text ?? "", Enabled.IsChecked == true,
            script ? "" : Prompt.Text ?? "", project, Key(Provider), string.IsNullOrWhiteSpace(Model.Text) ? null : Model.Text.Trim(),
            Key(Effort), Value(AgentName), Value(Permission), Review.IsChecked, Value(Sandbox), CatchUp.IsChecked == true,
            [.. _cards.Select(c => c.Read())])
        {
            Tier = Value(Tier), Space = Value(Space), Label = Value(SessionLabel),
            Script = script ? Value(Script) : null,
            ScriptArguments = script ? Value(Arguments) : null,
            ScriptMode = direct ? "direct" : null, ScriptAccess = direct && Writes.IsChecked == true ? "write" : null,
            Options = new SessionOptionsChoice(Children.IsChecked == true, context, Confidential.IsChecked == true ? true : null, FastMode.IsChecked),
            RunsOn = Value(Machine), RunsOnTags = Values(Tags), PublishTo = Value(Publish), MaxRuns = maxRuns,
            Notify = Notifications.SelectedIndex switch { 2 => "always", 1 => "failures", _ => null },
            Autonomy = Value(Policy) is { } policy ? JsonSerializer.Deserialize(policy, DesktopJsonContext.Default.AutomationAutonomyItem) : null,
        };
        return new(_epoch, input, Local.IsChecked == true ? project : null);
    }

    private void ScriptsClick(object? sender, RoutedEventArgs e) => _ = ActAsync(async () =>
    {
        var response = await _service.ScriptsAsync(new(_epoch, Key(Project)), _closed.Token);
        Check(response.Status);
        Library.ItemsSource = response.Scripts.Select(s => new Choice(s.Name, $"{s.Name} · {s.Scope}")).ToList();
        Library.IsVisible = response.Scripts.Count > 0;
        if (!Library.IsVisible) Notice.Text = "No scripts are available for this project.";
    });

    private void AddTriggerClick(object? sender, RoutedEventArgs e)
    {
        if (TriggerType.SelectedItem is not AutomationTriggerType type) return;
        var item = AutomationTriggerCard.Create(type.Key);
        AddCard(item);
        UpdateActions();
        _cards[^1].BringIntoView();
    }

    private void AddCard(AutomationTriggerItem trigger)
    {
        var source = _sources.FirstOrDefault(s => s.Type == trigger.Type);
        var card = new AutomationTriggerCard(trigger, source);
        card.Remove.Click += (_, _) =>
        {
            _cards.Remove(card);
            Triggers.Children.Remove(card);
            UpdateActions();
        };
        card.Preview.Click += (_, _) => _ = ActAsync(() => PreviewAsync(card));
        card.Test.Click += (_, _) => _ = ActAsync(async () =>
        {
            var response = await _service.TestTriggerAsync(new(_epoch, Key(Project), card.Read(), Prompt.Text, card.Body), _closed.Token);
            Check(response.Status, response.Message);
            card.Result.Text = response.Message ?? "Connection successful.";
        });
        card.Try.Click += (_, _) => _ = ActAsync(async () =>
        {
            if (_current is not { } item || Dirty || Stale) throw new InvalidOperationException("Save the automation before trying it.");
            await CheckCurrentAsync();
            var response = await _service.TryRunAsync(new(_epoch, item.Id, _cards.IndexOf(card), card.Body), _closed.Token);
            Check(response.Status, response.Message);
            await ShowRunAsync(response.Run);
        });
        _cards.Add(card);
        Triggers.Children.Add(card);
    }

    private async Task PreviewAsync(AutomationTriggerCard card)
    {
        var trigger = card.Read();
        if (card.Schedule)
        {
            var preview = _service.Preview(new(_epoch, trigger));
            Check(preview.Status, preview.Message);
            card.Result.Text = string.Join("    ", preview.Times.Select(t => t.ToLocalTime().ToString("ddd, MMM d HH:mm")));
            if (preview.Times.Count == 0) card.Result.Text = "No upcoming runs.";
        }
        else
        {
            var sample = await _service.SampleEventAsync(new(_epoch, Key(Project), trigger, Prompt.Text, card.Body), _closed.Token);
            Check(sample.Status, sample.Message);
            card.Result.Text = string.Join("\n", new[] { sample.Detail, sample.Prompt, sample.ReplyTo }.Where(v => v is not null));
        }
    }
}
