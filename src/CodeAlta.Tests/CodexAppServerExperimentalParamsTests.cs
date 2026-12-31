using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using CodeAlta.CodexAppServer.Protocol;

namespace CodeAlta.Tests;

[TestClass]
public sealed class CodexAppServerExperimentalParamsTests
{
    [TestMethod]
    public void ExperimentalParameters_AreOmittedUnlessProvided()
    {
        var context = CodexProtocolJsonContext.Default;
        RoundTrip("{}", context.ThreadStartParams);
        RoundTrip("{}", context.ThreadListParams);
        RoundTrip("""{"threadId":"t"}""", context.ThreadResumeParams);
        RoundTrip("""{"threadId":"t","input":[]}""", context.TurnStartParams);
        RoundTrip("""{"threadId":"t","expectedTurnId":"u","input":[]}""", context.TurnSteerParams);
    }

    [TestMethod]
    public void ThreadParameters_RetainProjectEnvironmentAndResumeOptions()
    {
        var context = CodexProtocolJsonContext.Default;
        RoundTrip("""
            {
              "allowProviderModelFallback":false,"daybreakEnabled":false,"experimentalRawEvents":true,
              "historyMode":"paginated","mockExperimentalField":"test","multiAgentMode":"explicitRequestOnly",
              "permissions":"profile","projectId":"project","runtimeWorkspaceRoots":["/work"],
              "environments":[{"environmentId":"local","cwd":"/work","runtimeWorkspaceRoots":["/work"]}],
              "selectedCapabilityRoots":[{"id":"root","location":{"type":"environment","environmentId":"local","path":"/work"}}]
            }
            """, context.ThreadStartParams);
        RoundTrip("""{"parentThreadId":"parent","projectId":"project"}""", context.ThreadListParams);
        RoundTrip("""
            {
              "threadId":"t","path":"/work/rollout.jsonl","permissions":"profile","runtimeWorkspaceRoots":["/work"],
              "initialTurnsPage":{"itemsView":"full","limit":5,"sortDirection":"desc"}
            }
            """, context.ThreadResumeParams);
        RoundTrip("""
            {"threadId":"t","history":[{"type":"message","role":"user","content":[{"type":"input_text","text":"hello"}]}]}
            """, context.ThreadResumeParams);
        var response = JsonSerializer.Deserialize(
            """{"initialTurnsPage":{"data":[],"nextCursor":"next"}}""", context.ThreadResumeResponse);
        Assert.AreEqual("next", response?.InitialTurnsPage?.NextCursor);
    }

    [TestMethod]
    public void Responses_RetainRoutingAndThreadPermissions()
    {
        var context = CodexProtocolJsonContext.Default;
        RoundTrip("""
            {
              "requiresOpenaiAuth":true,
              "workspaceRouting":{"accountRoutingOverride":"us_cr","backendOrigin":"https://example.com","chatgptAccountId":"account"}
            }
            """, context.GetAccountResponse);
        const string thread = """
            {
              "activePermissionProfile":{"id":"work","extends":":workspace"},
              "multiAgentMode":"explicitRequestOnly","runtimeWorkspaceRoots":["/work"],
              "thread":{"daybreakEnabled":false,"environments":[{"environmentId":"local","cwd":"/work","runtimeWorkspaceRoots":["/work"]}]}
            }
            """;
        var started = JsonSerializer.Deserialize(thread, context.ThreadStartResponse)!;
        var resumed = JsonSerializer.Deserialize(thread, context.ThreadResumeResponse)!;
        Assert.AreEqual("work", started.ActivePermissionProfile?.Id);
        Assert.AreEqual(":workspace", started.ActivePermissionProfile?.Extends);
        Assert.AreEqual(started.ActivePermissionProfile, resumed.ActivePermissionProfile);
        Assert.IsInstanceOfType<MultiAgentMode.ExplicitRequestOnly>(started.MultiAgentMode);
        Assert.AreEqual(started.MultiAgentMode, resumed.MultiAgentMode);
        Assert.AreEqual("/work", started.RuntimeWorkspaceRoots?.Single().Value);
        Assert.AreEqual("/work", resumed.RuntimeWorkspaceRoots?.Single().Value);
        Assert.AreEqual(false, started.Thread.DaybreakEnabled);
        var environment = resumed.Thread.Environments!.Single();
        Assert.AreEqual("local", environment.EnvironmentId);
        Assert.AreEqual("/work", environment.Cwd.Value);
        Assert.AreEqual("/work", environment.RuntimeWorkspaceRoots.Single().Value);
    }

    [TestMethod]
    public void TurnParameters_RetainContextMetadataAndExplicitClearing()
    {
        var context = CodexProtocolJsonContext.Default;
        RoundTrip("""
            {
              "threadId":"t","input":[],"additionalContext":{"file":{"kind":"untrusted","name":"readme","value":"hello"}},
              "collaborationMode":{"mode":"plan","settings":{"model":"model","reasoning_effort":"high"}},
              "cyberAccessProgram":"standard","environments":[],"multiAgentMode":"proactive",
              "permissions":"profile","runtimeWorkspaceRoots":["/work"],"responsesapiClientMetadata":{"trace":"start"}
            }
            """, context.TurnStartParams);
        RoundTrip("""
            {"threadId":"t","expectedTurnId":"u","input":[],"additionalContext":{},"responsesapiClientMetadata":{"trace":"steer"}}
            """, context.TurnSteerParams);
    }

    private static void RoundTrip<T>(string json, JsonTypeInfo<T> type)
    {
        var value = JsonSerializer.Deserialize(json, type)!;
        Assert.IsTrue(JsonElement.DeepEquals(JsonElement.Parse(json), JsonSerializer.SerializeToElement(value, type)), json);
    }
}
