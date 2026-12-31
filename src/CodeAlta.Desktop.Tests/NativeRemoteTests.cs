using Avalonia.Controls;
using Avalonia.Headless;
using CodeAlta.Desktop.Fleet;
using CodeAlta.Desktop.Native;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Desktop.Tests;

[TestClass]
[DoNotParallelize]
public sealed class NativeRemoteTests
{
    private const string Epoch = "native-remote";
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public Task LocalProfile_OpensTheMachineViewerWithoutCreatingAnIdentityOrListening() => NativeUiTest.RunAsync(async () =>
    {
        var root = Directory.CreateTempSubdirectory("alta-native-remote-");
        try
        {
            await using var host = await FleetNodeFixture.CreateHostAsync(root.FullName, new(), false, TestContext.CancellationToken);
            await using var remote = new NativeRemote(host, Epoch);
            await remote.Ready.WithinAsync(TestTime.Seconds(15));
            var window = new RemoteWindow(remote);
            window.Show();
            try
            {
                Assert.IsTrue(window.FindControl<TabControl>("Sections")!.IsEnabled);
                Assert.IsTrue(window.FindControl<TextBlock>("Empty")!.IsVisible);
                Assert.IsFalse(window.FindControl<Button>("Send")!.IsEnabled);
                Assert.AreNotEqual('\0', window.FindControl<TextBox>("PairLink")!.PasswordChar);
                Assert.AreNotEqual('\0', window.FindControl<TextBox>("Enrollment")!.PasswordChar);
                Assert.IsFalse(remote.Machines.ThisComputer(new(Epoch)).Listening);
                Assert.IsFalse(root.EnumerateFiles("device-key.json", SearchOption.AllDirectories).Any());
                using var capture = window.CaptureRenderedFrame();
                Assert.IsNotNull(capture);
            }
            finally { await window.ShutDownAsync(); }
        }
        finally { root.Delete(recursive: true); }
    });

    [TestMethod]
    public async Task PairedNode_UsesItsOwnProviderAndJournalForBothTheFirstPromptAndTheFollowUp()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        timeout.CancelAfter(TestTime.Seconds(40));
        var token = timeout.Token;
        await using var fixture = await FleetNodeFixture.StartAsync(token);
        var folder = Directory.CreateDirectory(Path.Combine(fixture.Root, "remote-project")).FullName;
        var nodeProject = await fixture.Host.ProjectCatalog.UpsertFromPathAsync(folder, token);
        var local = new ScriptedFleetProvider();
        await using var host = await FleetNodeFixture.CreateHostAsync(Path.Combine(fixture.Root, "local-desktop"), local, false, token);
        await using var remote = new NativeRemote(host, Epoch);
        await remote.Ready.WithinAsync(TestTime.Seconds(15), token);
        var link = new MachinePairLinkRequest(Epoch, fixture.CreatePairingLink());
        var preview = remote.Machines.PreviewPairing(link);
        Assert.AreEqual("ok", preview.Status);
        Assert.IsFalse(preview.AlreadyPaired);
        Assert.AreEqual(0, remote.Hosts.Remotes.Count);
        var pairing = await remote.Machines.PairAsync(link, token);
        Assert.AreEqual("ok", pairing.Status, pairing.Message);
        var machine = remote.Startup.Fleet.Find(preview.DeviceId!);
        Assert.IsNotNull(machine);
        while (machine.State != RemoteMachineState.Online || machine.Listing.Info is null) await Task.Delay(20, token);
        var choices = MachinesService.Choices(machine.Listing.Info, null);
        var project = choices.Projects.Single(p => p.Id == nodeProject.Id);
        var provider = choices.Providers.Single();
        Assert.AreEqual("scripted", provider.Key);
        fixture.Provider.Turns.Enqueue((_, _) => Task.FromResult(ScriptedFleetProvider.Answer("first response")));
        fixture.Provider.Turns.Enqueue((_, _) => Task.FromResult(ScriptedFleetProvider.Answer("second response")));
        var start = await remote.Machines.NewSessionAsync(new(Epoch, machine.Machine.DeviceId, "first", project.Id,
            "first prompt", provider.Key, provider.DefaultModelId), token);
        Assert.AreEqual("ok", start.Status, start.Message);
        Assert.IsNotNull(start.SessionId);
        var conversation = new RemoteConversation(machine, start.SessionId);
        Assert.IsTrue(conversation.CanDrive);
        Assert.AreEqual(preview.DeviceId, conversation.MachineId);
        await UntilAnswerAsync("first response");
        var sent = await conversation.SendAsync("follow up", [], token);
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, sent.Outcome, sent.Code);
        await UntilAnswerAsync("second response");
        Assert.IsTrue(local.Prompts.IsEmpty);
        Assert.AreEqual(2, fixture.Provider.Prompts.Count);

        async Task UntilAnswerAsync(string expected)
        {
            await foreach (var update in conversation.WatchAsync(100, token))
                if (!update.Busy && update.Messages.Contains(new NativeMessage("Assistant", expected))) return;
            Assert.Fail("The remote session stopped before the reply arrived.");
        }
    }
}
