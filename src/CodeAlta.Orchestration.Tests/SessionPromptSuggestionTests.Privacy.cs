using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Orchestration.Tests;

public sealed partial class SessionPromptSuggestionTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SeparateSuggestion_MasksNewSecretsInLiveAndResumedHistory(bool resume)
    {
        using var temp = TempDirectory.Create();
        const string value = "synthetic-rotation-value";
        var provider = new AnsweringProvider { Reply = $"Earlier answer {value}" };
        await using var host = await CreateHostAsync(temp, provider, showsSuggestions: true);
        var settings = new CodeAltaConfigStore(host.CatalogOptions);
        settings.SaveGlobalPromptSuggestions(false);
        var id = (await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Rotation")).SessionId;
        await SendAsync(host, id, $"Earlier question {value}");
        if (resume)
            Assert.IsTrue(await host.RuntimeService.DetachRuntimeSessionAsync(id).WithinAsync(TestDeadlines.Hang));

        // The journal and any attached session have already recorded this text as ordinary input and output.
        // Rotate during the next answer so reloading the session alone cannot protect the prediction.
        var masker = host.AgentHub.SecretMasker!;
        Assert.IsFalse(masker.Contains(value));
        provider.OnAnswer = () => masker.Retain(value);
        provider.Reply = "Current answer";
        provider.PredictionReply.SetResult("""{"suggestion":"show tests"}""");
        settings.SaveGlobalPromptSuggestionSettings(true, PromptSuggestionMode.Separate, "prediction-model");
        await SendAsync(host, id, "Current question");
        await provider.PredictionStarted.Task.WithinAsync(TestDeadlines.Hang);

        var request = provider.Requests.Single(static request => request.IsPromptPrediction);
        var transcript = ((AgentMessagePart.Text)request.Conversation.Single().Parts.Single()).Value;
        Assert.IsFalse(transcript.Contains(value, StringComparison.Ordinal));
        StringAssert.Contains(transcript, $"Earlier question {AgentSecretMasker.Mask}");
        StringAssert.Contains(transcript, $"Earlier answer {AgentSecretMasker.Mask}");
        StringAssert.Contains(transcript, "Current question");
        StringAssert.Contains(transcript, "Current answer");
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task SeparateSuggestion_RechecksManagedPolicyAndProviderSpaceAfterTheAnswer(bool changePolicy)
    {
        using var temp = TempDirectory.Create();
        var provider = new AnsweringProvider();
        var options = new CatalogOptions { GlobalRoot = temp.GlobalRoot };
        var settings = new CodeAltaConfigStore(options);
        settings.SaveGlobalPromptSuggestionMode(PromptSuggestionMode.Separate);
        var key = provider.Descriptor.ProviderId.Value;
        // Space assignments are saved beside a provider definition. The host replaces its runtime with our fake.
        if (!changePolicy)
            await File.AppendAllTextAsync(options.ConfigPath, $"\n[providers.{key}]\ntype = 'claude-code'\nenabled = true\n");
        await using var host = await CreateHostAsync(temp, provider, showsSuggestions: true);
        var session = await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Revoked");
        var runtime = host.RuntimeService;
        Assert.IsNull(runtime.ManagedPolicies.Current.SendRefusal);
        Assert.IsTrue(runtime.IsProviderInSpace(key, null));
        provider.OnAnswer = changePolicy
            ? () => runtime.ManagedPolicies.Set("org:policy", new ManagedPolicy { Source = "Organization", FreshPolicyMissing = true })
            : () => settings.SaveGlobalSpaceAssignment(SpaceResourceKind.Provider, key, ["business"]);
        provider.PredictionReply.SetResult("""{"suggestion":"show tests"}""");

        await SendAsync(host, session.SessionId);
        if (changePolicy) Assert.IsNotNull(runtime.ManagedPolicies.Current.SendRefusal);
        else Assert.IsFalse(await runtime.IsSessionProviderInSpaceAsync(session.SessionId).WithinAsync(TestDeadlines.Hang));
        Assert.IsFalse(await runtime.CanPredictAsync(session.SessionId, key, CancellationToken.None).AsTask().WithinAsync(TestDeadlines.Hang));
        Assert.IsTrue(await runtime.DetachRuntimeSessionAsync(session.SessionId).WithinAsync(TestDeadlines.Hang));
        Assert.HasCount(1, provider.Requests, "Only the already admitted foreground request may reach the provider.");
        Assert.IsNull((await ObserveAsync(host, session)).PromptSuggestion);
    }

    [TestMethod]
    [DataRow("mask")]
    [DataRow("policy")]
    [DataRow("space")]
    public async Task QueuedPredictionRechecksPolicyAndMasksBeforeTruncationAtDispatch(string change)
    {
        using var temp = TempDirectory.Create();
        var provider = new AnsweringProvider();
        var options = new CatalogOptions { GlobalRoot = temp.GlobalRoot };
        var settings = new CodeAltaConfigStore(options);
        settings.SaveGlobalPromptSuggestions(false);
        var key = provider.Descriptor.ProviderId.Value;
        if (change == "space")
            await File.AppendAllTextAsync(options.ConfigPath, $"\n[providers.{key}]\ntype = 'claude-code'\nenabled = true\n");
        await using var host = await CreateHostAsync(temp, provider, showsSuggestions: true);
        var id = (await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Waiting")).SessionId;
        const string marker = "synthetic-rotated-secret";
        await SendAsync(host, id, $"{marker}{new string('x', 2036)}");
        var state = await host.SessionViewCatalog.JournalStore.CreateSessionStore().GetStateAsync(id);
        var run = provider.Requests.Single().RunId;
        var input = new AgentPredictionInput(run, "fake-model", temp.ProjectRoot, state!,
            AgentSession.PredictionHistory(await host.RuntimeService.GetHistoryAsync(id), run));
        var gate = host.ModelProviderRegistry.GetRequestGate(provider.Descriptor.ProviderId)!;
        gate.SetLimit(1);
        provider.PredictionReply.SetResult("""{"suggestion":"show tests"}""");
        settings.SaveGlobalPromptSuggestionMode(PromptSuggestionMode.Separate);
        var strategy = new StandalonePromptPrediction(host.AgentHub, key, settings.LoadGlobalPromptSuggestionSettings(), host.RuntimeService);
        Task<AgentPredictionResult> work;
        using (await gate.AcquireAsync())
        {
            work = strategy.PredictAsync(input, static () => true, CancellationToken.None);
            await WaitForQueueAsync().WithinAsync(TestDeadlines.Hang);
            Assert.AreEqual(1, gate.WaitingCount);
            if (change == "policy")
                host.RuntimeService.ManagedPolicies.Set("org:policy", new ManagedPolicy { Source = "Organization", FreshPolicyMissing = true });
            else if (change == "space")
                settings.SaveGlobalSpaceAssignment(SpaceResourceKind.Provider, key, ["business"]);
            else host.AgentHub.SecretMasker!.Retain(marker);
        }
        var result = await work.WithinAsync(TestDeadlines.Hang);
        if (change == "mask")
        {
            Assert.AreEqual("show tests", result.Suggestion);
            var prompt = provider.Requests.Single(static p => p.IsPromptPrediction).Conversation.Single();
            var text = ((AgentMessagePart.Text)prompt.Parts.Single()).Value;
            Assert.IsFalse(text.Contains("rotated-secret", StringComparison.Ordinal));
            Assert.IsFalse(text.Contains("secret", StringComparison.Ordinal), "Even a suffix cut from a secret must not escape.");
        }
        else
        {
            Assert.IsNull(result.Suggestion);
            Assert.HasCount(1, provider.Requests);
        }

        async Task WaitForQueueAsync()
        {
            while (gate.WaitingCount == 0 && !work.IsCompleted) await Task.Yield();
        }
    }
}
