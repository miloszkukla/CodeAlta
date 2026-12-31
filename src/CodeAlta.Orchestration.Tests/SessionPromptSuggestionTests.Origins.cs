using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Orchestration.Tests;

public sealed partial class SessionPromptSuggestionTests
{
    [TestMethod]
    [DataRow("send", false)]
    [DataRow("send", true)]
    [DataRow("steer", false)]
    [DataRow("steer", true)]
    [DataRow("queue", false)]
    [DataRow("queue", true)]
    public async Task OnlyPersonalMobileRelaysQualifyForPredictionsAndSubsequentContext(string kind, bool mobile)
    {
        using var temp = TempDirectory.Create();
        var provider = new AnsweringProvider { Reply = "relay answer" };
        provider.PredictionReply.SetResult("""{"suggestion":"show tests"}""");
        var options = new CatalogOptions { GlobalRoot = temp.GlobalRoot };
        await File.WriteAllTextAsync(options.ConfigPath, """
            [sessions]
            prompt_suggestions = true
            prompt_suggestion_mode = "separate"
            prompt_suggestion_sample_rate = 0.0
            prompt_suggestion_catch_up_sample_rate = 1.0
            """);
        var sender = new AltaActorProvenance
        {
            Kind = "plugin", PluginRuntimeKey = mobile ? "builtin:mobile" : "user:mobile", OnBehalfOfUser = true,
        };
        var trusted = SessionPromptProvenance.IsPersonalMobile(sender);
        Assert.AreEqual(mobile, trusted);
        string id;
        await using (var host = await CreateHostAsync(temp, provider, showsSuggestions: true))
        {
            var session = await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Relay");
            id = session.SessionId;
            var runtime = host.RuntimeService;
            if (kind == "queue")
                await runtime.QueuePromptAsync(session, "relay marker", "send", sender).WithinAsync(TestDeadlines.Hang);
            else
            {
                var steer = kind == "steer";
                var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                if (steer) provider.BeforeAnswerAsync = () => { ready.TrySetResult(); return resume.Task; };
                var sending = runtime.SendAsync(session, Options(provider, temp), new AgentSendOptions
                {
                    Input = AgentInput.Text(steer ? "opening marker" : "relay marker"),
                    IsRelayed = !steer, IsPersonalMobile = !steer && trusted,
                });
                if (steer)
                {
                    try
                    {
                        await ready.Task.WithinAsync(TestDeadlines.Hang);
                        await runtime.SteerAsync(session, Options(provider, temp), new AgentSteerOptions
                        {
                            Input = AgentInput.Text("relay marker"), IsRelayed = true, IsPersonalMobile = trusted,
                        }).WithinAsync(TestDeadlines.Hang);
                    }
                    finally { resume.TrySetResult(); }
                }
                await sending.WithinAsync(TestDeadlines.Hang);
            }
            await runtime.WhenSettledAsync(id).WithinAsync(TestDeadlines.Hang);
            var prompt = (await runtime.GetHistoryAsync(id)).OfType<AgentContentCompletedEvent>().Single(e => e.Content == "relay marker");
            Assert.AreEqual(!mobile, prompt.IsUntrustedRelay);
            Assert.IsFalse(prompt.IsNonHumanCaller);
            Assert.IsNull(prompt.Provenance);
            Assert.IsTrue(await runtime.DetachRuntimeSessionAsync(id).WithinAsync(TestDeadlines.Hang));
            await runtime.CatchUpExternalTurnsAsync(id).WithinAsync(TestDeadlines.Hang);
            Assert.AreEqual(mobile ? 1 : 0, provider.Requests.Count(static request => request.IsPromptPrediction));
        }

        provider.Reply = "public answer";
        await using var reopened = await CreateHostAsync(temp, provider, showsSuggestions: true);
        await SendAsync(reopened, id, "public prompt");
        await reopened.RuntimeService.DetachRuntimeSessionAsync(id).WithinAsync(TestDeadlines.Hang);
        await reopened.RuntimeService.CatchUpExternalTurnsAsync(id).WithinAsync(TestDeadlines.Hang);
        var transcript = PredictionTranscript(provider);
        StringAssert.Contains(transcript, "public prompt");
        Assert.AreEqual(mobile, transcript.Contains("relay marker", StringComparison.Ordinal));
        Assert.AreEqual(mobile, transcript.Contains("relay answer", StringComparison.Ordinal));
        if (kind == "steer") Assert.AreEqual(mobile, transcript.Contains("opening marker", StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task HiddenQueueStaysPrivateAfterPromotionAndRestart(bool showBeforeDrain)
    {
        using var temp = TempDirectory.Create();
        var provider = new AnsweringProvider();
        var settings = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.GlobalRoot });
        settings.SaveGlobalPromptSuggestions(false);
        string? fork = null;
        await using (var host = await CreateHostAsync(temp, provider, showsSuggestions: true))
        {
            var source = await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Source");
            await SendAsync(host, source.SessionId);
            await host.Commands.AskSideQuestionAsync(source.SessionId, null, [], "private first question",
                (id, _) => { fork = id; return ValueTask.CompletedTask; }, static (_, _) => ValueTask.CompletedTask,
                CancellationToken.None).WithinAsync(TestDeadlines.Hang);
            Assert.IsNotNull(fork);
            var runtime = host.RuntimeService;
            var hidden = await runtime.TryGetResumableSessionAsync(fork);
            Assert.IsNotNull(hidden);
            Assert.IsTrue(hidden.Hidden);
            provider.Reply = "private answer";
            settings.SaveGlobalPromptSuggestionSettings(true, PromptSuggestionMode.Separate, null);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            provider.BeforeAnswerAsync = () => { ready.TrySetResult(); return resume.Task; };
            var sending = SendAsync(host, fork, "private follow up");
            try
            {
                await ready.Task.WithinAsync(TestDeadlines.Hang);
                var queued = await runtime.QueuePromptAsync(hidden, "private queue marker", "send", null).WithinAsync(TestDeadlines.Hang);
                Assert.IsTrue(queued.IsSideQuestion);
                if (showBeforeDrain) await runtime.ShowSideForkAsync(source.SessionId, fork, []).WithinAsync(TestDeadlines.Hang);
            }
            finally { resume.TrySetResult(); }
            await sending.WithinAsync(TestDeadlines.Hang);
            await runtime.WhenSettledAsync(fork).WithinAsync(TestDeadlines.Hang);
            var queuedPrompt = (await runtime.GetHistoryAsync(fork)).OfType<AgentContentCompletedEvent>().Single(e => e.Content == "private queue marker");
            Assert.AreEqual(AgentPromptProvenance.SideQuestion, queuedPrompt.Provenance);
            if (!showBeforeDrain) await runtime.ShowSideForkAsync(source.SessionId, fork, []).WithinAsync(TestDeadlines.Hang);
            Assert.IsFalse(provider.PredictionStarted.Task.IsCompleted);
        }

        provider.Reply = "public answer";
        provider.PredictionReply.SetResult("""{"suggestion":"show tests"}""");
        await using var reopened = await CreateHostAsync(temp, provider, showsSuggestions: true);
        var offered = FirstSuggestionAsync(reopened, fork!);
        await SendAsync(reopened, fork!, "public prompt");
        await offered.WithinAsync(TestDeadlines.Hang);
        var transcript = PredictionTranscript(provider);
        StringAssert.Contains(transcript, "public prompt");
        Assert.IsFalse(transcript.Contains("private", StringComparison.Ordinal));
    }

    private static string PredictionTranscript(AnsweringProvider provider)
        => ((AgentMessagePart.Text)provider.Requests.Last(static request => request.IsPromptPrediction).Conversation.Single().Parts.Single()).Value;
}
