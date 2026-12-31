using Avalonia.Controls;
using Avalonia.Interactivity;
using CodeAlta.Automations;
using CodeAlta.Catalog;
using CodeAlta.Desktop.Native;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Tests;

[TestClass]
[DoNotParallelize]
public sealed class NativeAutomationWindowTests
{
    private static readonly DateTimeOffset Noon = new(2026, 10, 6, 12, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public Task Editor_SavesPreviewsPausesAndRunsThroughTheScheduler() => NativeUiTest.RunAsync(async () =>
    {
        using var timeout = new CancellationTokenSource(TestTime.Seconds(30));
        var root = Directory.CreateTempSubdirectory("alta-native-automations-");
        try
        {
            var options = new CatalogOptions { GlobalRoot = root.FullName };
            var projects = new ProjectCatalog(options);
            var runner = new FakeAutomationRunner();
            await using var service = new AutomationService(options.ConfigPath, token => projects.LoadAsync(token),
                new AutomationStateStore(Path.Combine(root.FullName, "state.json"), false), runner, new AutomationClock { Now = Noon }, TimeZoneInfo.Utc);
            var rpc = new AutomationsService(service, projects, "test");
            var window = new AutomationWindow(rpc, "test", new([], [], [], null));
            T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
            void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            async Task ReadyAsync()
            {
                while (!Find<TabControl>("Pages").IsEnabled) await Task.Delay(20, timeout.Token);
            }
            window.Show();
            try
            {
                await ReadyAsync();
                Find<TextBox>("TaskName").Text = "Morning brief";
                Find<TextBox>("Prompt").Text = "Summarize yesterday's changes.";
                Find<TabControl>("Pages").SelectedIndex = 1;
                Click("AddTrigger");
                var card = (AutomationTriggerCard)Find<StackPanel>("Triggers").Children.Single();
                card.Preview.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await ReadyAsync();
                Assert.IsFalse(string.IsNullOrWhiteSpace(card.Result.Text));
                Assert.IsTrue(Find<Button>("Save").IsEnabled);
                Click("Save");
                await ReadyAsync();
                var item = (await rpc.ListAsync(new("test"), timeout.Token)).Items.Single();
                Assert.AreEqual("Morning brief", item.Name);
                Assert.IsFalse(item.Enabled);
                Assert.AreEqual("09:00", item.Triggers.Single().At.Single());
                Assert.IsTrue(File.ReadAllText(options.ConfigPath).Contains(item.Id, StringComparison.Ordinal));
                Click("Toggle");
                await ReadyAsync();
                Assert.AreEqual(Noon.AddHours(21), service.NextDue(item.Id));
                Click("Pause");
                await ReadyAsync();
                Assert.IsTrue(service.Paused);
                Click("RunNow");
                var run = await runner.NextAsync();
                run.Complete(new(AutomationRun.Completed, null));
                await ReadyAsync();
                Assert.AreEqual(item.Prompt, run.Prompt);
                Assert.AreEqual(3, Find<TabControl>("Pages").SelectedIndex);
                Assert.AreEqual("session-1", rpc.Runs(new("test", item.Id, 1)).Runs.Single().SessionId);
                Assert.IsTrue(Find<StackPanel>("History").Children.Count > 0);

                // A repository or another window can replace the definition between review and execution.
                var config = await File.ReadAllTextAsync(options.ConfigPath, timeout.Token);
                await File.WriteAllTextAsync(options.ConfigPath, config.Replace("Morning brief", "Changed elsewhere", StringComparison.Ordinal), timeout.Token);
                Click("RunNow");
                await ReadyAsync();
                Assert.AreEqual(1, runner.Starts.Count);
                Assert.IsFalse(Find<Button>("RunNow").IsEnabled);
                Click("Discard");
                Assert.AreEqual("Changed elsewhere", Find<TextBox>("TaskName").Text);
            }
            finally { window.Close(); }
        }
        finally { root.Delete(recursive: true); }
    });

    [TestMethod]
    public Task TriggerCards_RoundTripSchedulesRepositoryFiltersAndSourceSettings() => NativeUiTest.RunAsync(() =>
    {
        foreach (var type in new[] { "hourly", "daily", "weekly", "cron" })
        {
            var trigger = new AutomationTriggerCard(AutomationTriggerCard.Create(type), null).Read();
            Assert.IsTrue(AutomationsService.TryRead(trigger, out var schedule));
            Assert.IsTrue(AutomationSchedule.TryCreate(schedule!, out var rules, out var message), message ?? "");
            Assert.IsNotNull(rules!.Next(Noon, TimeZoneInfo.Utc));
        }

        var issue = AutomationTriggerCard.Create("issue") with { Event = "labeled", Label = "triage", Authors = "anyone" };
        Assert.AreEqual(issue, new AutomationTriggerCard(issue, null).Read());
        var source = AutomationTriggerCard.Create("example.events") with { Source = new(["opened"], """{"flag":true}""") };
        var current = new AutomationTriggerCard(source, null).Read();
        Assert.AreEqual("opened", current.Source!.On.Single());
        Assert.AreEqual(source.Source!.SettingsJson, current.Source.SettingsJson);
        return Task.CompletedTask;
    });
}
