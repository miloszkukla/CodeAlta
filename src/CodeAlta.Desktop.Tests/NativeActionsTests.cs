using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using CodeAlta.Agent;
using CodeAlta.Desktop.Native;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Orchestration.Hosting;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Desktop.Tests;

[TestClass]
[DoNotParallelize]
public sealed class NativeActionsTests
{
    [TestMethod]
    public Task SessionWindow_AppliesTheSelectedEffortAndRetrievesAQueuedPrompt() => NativeUiTest.RunAsync(async () =>
    {
        var root = Directory.CreateTempSubdirectory("alta-native-actions-");
        try
        {
            using var timeout = new CancellationTokenSource(TestTime.Seconds(30));
            var token = timeout.Token;
            var provider = new AltaSessionSelectionTests.GatedProvider();
            await using var host = await CodeAltaHost.CreateAsync(new CodeAltaHostOptions
            {
                GlobalRoot = root.CreateSubdirectory("catalog").FullName,
                CurrentProjectPath = root.CreateSubdirectory("project").FullName,
                HasInteractiveUi = true, ReadsUserHome = false, StartPlugins = false, ReviewOwnedCommandPermissions = true,
                ConfigureModelProviders = registry => registry.RegisterOrReplace(provider.Descriptor, () => provider),
            }, token);
            var app = new NativeSessions(host);
            var session = await app.CreateAsync(null, "gated", token);
            await app.ModelsAsync("gated", token);
            string? restored = null;
            var owner = new Window();
            owner.Show();
            try
            {
                var descriptor = await app.GetSessionAsync(session.Id, token);
                var dialog = new SessionActionsWindow(host, Guid.NewGuid().ToString("D"), descriptor, null, "large", text => restored = text);
                var result = dialog.ShowDialog<OwnedSessionSelection?>(owner);
                await ReadyAsync(dialog, token);
                var effort = dialog.FindControl<ComboBox>("EffortPicker")!;
                effort.SelectedItem = effort.Items.Single(value => value?.ToString() == "XHigh");
                var apply = dialog.FindControl<Button>("Apply")!;
                Assert.IsTrue(apply.IsEnabled, dialog.FindControl<TextBlock>("Notice")!.Text ?? "");
                apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var selection = await result.WithinAsync(TestTime.Seconds(10), token);
                Assert.IsNotNull(selection);
                Assert.AreEqual("large", selection.ModelId);
                Assert.AreEqual(AgentReasoningEffort.XHigh, selection.ReasoningEffort);

                var hold = provider.Hold();
                try
                {
                    var receipt = await app.SendAsync(session.Id, "Initial prompt", selection.ModelId, token, prepared: selection);
                    Assert.IsNotNull(receipt);
                    while (true)
                    {
                        lock (provider.Turns) if (provider.Turns.Count > 0) break;
                        await Task.Delay(20, token);
                    }
                    Assert.AreEqual(AgentReasoningEffort.XHigh, provider.Turns[0].Effort);
                    await app.SendAsync(session.Id, "Follow up", "large", token);
                    var queue = new SessionActionsWindow(host, Guid.NewGuid().ToString("D"), descriptor, null, "large", text => restored = text);
                    queue.Show();
                    try
                    {
                        await ReadyAsync(queue, token);
                        queue.FindControl<TabControl>("Pages")!.SelectedIndex = 1;
                        var move = queue.FindControl<StackPanel>("QueueItems")!.GetLogicalDescendants().OfType<Button>()
                            .Single(b => b.Content?.ToString() == "Move to composer");
                        move.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        await ReadyAsync(queue, token);
                        Assert.AreEqual("Follow up", restored);
                        Assert.AreEqual(0, (await host.RuntimeService.GetQueuedPromptsAsync(descriptor, token)).Count);
                    }
                    finally { queue.Close(); }
                    hold.TrySetResult();
                    await receipt.Completion.WithinAsync(TestTime.Seconds(10), token);
                    Assert.AreEqual(1, provider.Turns.Count);
                }
                finally { hold.TrySetResult(); }
            }
            finally { owner.Close(); }
        }
        finally { root.Delete(recursive: true); }
    });

    private static async Task ReadyAsync(SessionActionsWindow window, CancellationToken token)
    {
        while (!window.FindControl<TabControl>("Pages")!.IsEnabled) await Task.Delay(20, token);
    }

    [TestMethod]
    public void Usage_PreservesUnknownCountsAndMultipleCostUnits()
    {
        var summary = new SessionUsageSummary(new("42", null, null, null, null, "0", null, null),
            [new("0.11", "USD"), new("7", "credits")]);
        var text = SessionUsageText.Describe(new("saved_session", "epoch", "session", null, null, null, null, summary));
        StringAssert.Contains(text, "Output   —");
        StringAssert.Contains(text, "Reasoning   0");
        StringAssert.Contains(text, "0.11 USD");
        StringAssert.Contains(text, "7 credits");
    }
}
