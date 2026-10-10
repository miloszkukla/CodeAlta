using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Agent.Runtime;

namespace CodeAlta.Agent.Codex.Tests;

[TestClass]
public sealed class CodexEarlySteeringTests
{
    [TestMethod]
    public async Task InitialStartedNotificationBeforeAcknowledgement_KeepsItsOriginalRunOwner()
    {
        await using var fixture = new CodexReviewCoreFixture();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Factory.Configure = server => server.OnRequest = async (fake, frame) =>
        {
            if (frame.GetProperty("method").GetString() != "turn/start") return false;
            await fake.StartNativeTurnAsync("turn-1");
            await fake.ItemAsync("item/started", "turn-1", ScriptedCodexServer.Command("early-barrier", "inProgress"));
            start.TrySetResult();
            return true;
        };
        await fixture.CreateAsync();
        var sending = fixture.Session.SendAsync(new() { Input = AgentInput.Text("initial input") });
        await start.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitForNativeBarrierAsync(fixture.Executor, "turn-1");
        var pending = fixture.Executor.GetPendingProviderTurn("session");
        fixture.Server.Disconnect();
        await Assert.ThrowsAsync<IOException>(() => sending.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.IsNull(pending, "The initial owned turn/started cannot become an unclaimed provider-initiated turn while its start acknowledgement is pending.");
        Assert.AreEqual(1, fixture.Server.Requests("turn/start").Length);
        Assert.AreEqual(0, fixture.Server.Requests("turn/steer").Length);
        Assert.AreEqual(1, fixture.Factory.Connections.Count);
    }

    [TestMethod]
    public async Task EarlySteering_WaitsForDurableStartAcknowledgementAndIsNotSentAgain()
    {
        await using var fixture = new CodexReviewCoreFixture();
        var start = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var checkpoint = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var paused = false;
        fixture.Factory.Configure = server => server.OnRequest = async (fake, frame) =>
        {
            if (frame.GetProperty("method").GetString() != "turn/start") return false;
            if (fake.Requests("turn/start").Length == 2)
            {
                await fake.StartNativeTurnAsync("turn-2");
                await fake.ItemAsync("item/started", "turn-2", ScriptedCodexServer.Command("early-barrier", "inProgress"));
                start.TrySetResult(frame);
            }
            else
            {
                var turn = fake.Requests("turn/start").Length == 1 ? "turn-1" : "turn-3";
                await fake.ReplyAsync(frame, new JsonObject { ["turn"] = ScriptedCodexServer.Turn(turn, "inProgress") });
                await fake.TextTurnAsync(turn, "next answer");
            }
            return true;
        };
        await fixture.CreateAsync(beforeState: async state =>
        {
            if (paused || state.ProviderState is not { } binding || !binding.TryGetProperty("TurnId", out var turn) || turn.GetString() != "turn-2") return;
            paused = true;
            checkpoint.TrySetResult();
            await release.Task;
        });
        await fixture.Session.SendAsync(new() { Input = AgentInput.Text("warmup input") }).WaitAsync(TimeSpan.FromSeconds(5));
        var sending = fixture.Session.SendAsync(new() { Input = AgentInput.Text("initial input") });
        var request = await start.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var run = new AgentRunId(request.GetProperty("params").GetProperty("clientUserMessageId").GetString()!);
        await WaitForNativeBarrierAsync(fixture.Executor, "turn-2");

        var steering = fixture.Session.SteerAsync(new() { Input = AgentInput.Text("accepted steering"), ExpectedRunId = run, ExpectedTurnId = "turn-2" });
        var replied = false;
        try
        {
            await fixture.Server.Client.AccountReadAsync(new());
            await Task.Delay(100);
            Assert.AreEqual(0, fixture.Server.Requests("turn/steer").Length, "Native turn/started is not a durable turn/start acknowledgement.");
            Assert.IsFalse(steering.IsCompleted);
            await fixture.Server.ReplyAsync(request, new JsonObject { ["turn"] = ScriptedCodexServer.Turn("turn-2", "inProgress") });
            replied = true;
            await checkpoint.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await fixture.Server.Client.AccountReadAsync(new());
            await Task.Delay(100);
            Assert.AreEqual(0, fixture.Server.Requests("turn/steer").Length, "The start acknowledgement must be durably committed before steering intent or native admission.");
            Assert.IsFalse(steering.IsCompleted);
            var previous = (await fixture.Store.GetStateAsync("session"))!.ProviderState!.Value;
            Assert.AreEqual(0, previous.GetProperty("AcceptedInputs").GetArrayLength());
            Assert.AreEqual(1, previous.GetProperty("Users").GetInt32());
        }
        finally
        {
            release.TrySetResult();
            if (!replied) await fixture.Server.ReplyAsync(request, new JsonObject { ["turn"] = ScriptedCodexServer.Turn("turn-2", "inProgress") });
        }
        Assert.AreEqual(run, await steering.WaitAsync(TimeSpan.FromSeconds(5)));
        await fixture.Server.ItemAsync("item/completed", "turn-2", ScriptedCodexServer.Command("early-barrier", "completed", "observed native output"));
        await fixture.Server.TextTurnAsync("turn-2", "first answer");
        await sending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(2, fixture.Server.Requests("turn/start").Length, "Accepted steering cannot produce an automatic replay turn.");
        await fixture.Session.SendAsync(new() { Input = AgentInput.Text("next input") }).WaitAsync(TimeSpan.FromSeconds(5));

        var input = fixture.Server.Requests("turn/start")[2].GetProperty("params").GetProperty("input");
        Assert.AreEqual(1, input.GetArrayLength(), "The start acknowledgement must not overwrite the count of an already accepted steering input.");
        Assert.AreEqual("next input", input[0].GetProperty("text").GetString());
        var steer = fixture.Server.Requests("turn/steer").Single().GetProperty("params");
        Assert.AreEqual("turn-2", steer.GetProperty("expectedTurnId").GetString());
        var clientId = steer.GetProperty("clientUserMessageId").GetString();
        var accepted = (await fixture.Store.GetStateAsync("session"))!.ProviderState!.Value.GetProperty("AcceptedInputs")[0];
        Assert.AreEqual(clientId, accepted.GetProperty("ClientMessageId").GetString());
        Assert.IsTrue(accepted.GetProperty("Accepted").GetBoolean());
        Assert.IsTrue(accepted.GetProperty("Journaled").GetBoolean());
        var history = await fixture.Session.GetHistoryAsync();
        Assert.AreEqual(1, history.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.userMessage" && item.Raw.TryGetProperty("nativeClientMessageId", out var id) && id.GetString() == clientId));
        Assert.AreEqual(1, history.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.toolMessage"));
        Assert.AreEqual(3, fixture.Server.Requests("turn/start").Length);
        Assert.AreEqual(1, fixture.Factory.Connections.Count);
    }

    [TestMethod]
    public async Task EarlySteering_EndedOriginalTurnIsRejectedAfterItsAcknowledgement()
    {
        await using var fixture = new CodexReviewCoreFixture();
        var start = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Factory.Configure = server => server.OnRequest = async (fake, frame) =>
        {
            if (frame.GetProperty("method").GetString() != "turn/start") return false;
            await fake.StartNativeTurnAsync("turn-1");
            await fake.ItemAsync("item/started", "turn-1", ScriptedCodexServer.Command("early-barrier", "inProgress"));
            start.TrySetResult(frame);
            return true;
        };
        await fixture.CreateAsync();
        var initiated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = ((IAgentProviderInitiatedRuns)fixture.Session).OnProviderInitiatedRun(() => initiated.TrySetResult());
        var sending = fixture.Session.SendAsync(new() { Input = AgentInput.Text("initial input") });
        var request = await start.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var run = new AgentRunId(request.GetProperty("params").GetProperty("clientUserMessageId").GetString()!);
        await WaitForNativeBarrierAsync(fixture.Executor, "turn-1");
        var steering = fixture.Session.SteerAsync(new() { Input = AgentInput.Text("stale steering"), ExpectedRunId = run, ExpectedTurnId = "turn-1" });
        await fixture.Server.ItemAsync("item/completed", "turn-1", ScriptedCodexServer.Command("early-barrier", "completed", "observed native output"));
        await fixture.Server.TextTurnAsync("turn-1", "first answer");
        await fixture.Server.StartNativeTurnAsync("turn-2");
        await initiated.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual("turn-2", fixture.Executor.GetPendingProviderTurn("session"));
        await fixture.Server.ReplyAsync(request, new JsonObject { ["turn"] = ScriptedCodexServer.Turn("turn-1", "inProgress") });

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => steering.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.AreEqual(run, await sending.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.AreEqual(0, fixture.Server.Requests("turn/steer").Length);
        Assert.AreEqual(1, fixture.Server.Requests("turn/start").Length);
        Assert.AreEqual(0, (await fixture.Store.GetStateAsync("session"))!.ProviderState!.Value.GetProperty("AcceptedInputs").GetArrayLength());
        var history = await fixture.Session.GetHistoryAsync();
        Assert.AreEqual(1, history.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.userMessage"));
        Assert.AreEqual(1, history.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.assistantMessage" && item.Raw.GetRawText().Contains("first answer", StringComparison.Ordinal)));
        Assert.AreEqual(1, history.OfType<AgentRawEvent>().Count(item => item.BackendEventType == "local.toolMessage"));
        Assert.AreEqual(1, fixture.Factory.Connections.Count);
    }

    private static async Task WaitForNativeBarrierAsync(CodexTurnExecutor executor, string turn)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var call = new AgentMessagePart.ToolCall($"codex:thread-1:{turn}:early-barrier", "codex_native", JsonDocument.Parse("{}").RootElement.Clone());
        while (true)
        {
            try { executor.ResolveTool("session", call, null); return; }
            catch (InvalidOperationException) { await Task.Delay(1, deadline.Token); }
        }
    }
}
