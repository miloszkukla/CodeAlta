using System.Text.Json.Nodes;
using CodeAlta.Agent.Runtime.Tools;
using static CodeAlta.Agent.Codex.Tests.CodexBridgeTests;

namespace CodeAlta.Agent.Codex.Tests;

[TestClass]
public sealed class CodexNativeChildToolTests
{
    [TestMethod]
    public async Task ChildRestoresOnlyKeptToolsOnTheNextNativeTurn()
    {
        var loads = new List<string[]>();
        var transient = Tool("transient", (_, _) => Task.FromResult(Result("first turn only")));
        var echo = Tool("mcp__tiny__echo", (_, _) => Task.FromResult(Result("restored")));
        var activate = Tool("alta", (call, _) =>
        {
            call.RunTools!.Add([transient, echo]);
            call.RunTools.KeepLoaded(["mcp:tiny/echo"]);
            return Task.FromResult(Result("loaded"));
        });
        await using var fixture = new CodexNativeChildFixture((binding, _, _) => Task.FromResult(new AgentSessionCreateOptions
        {
            SessionId = binding.SessionId, WorkingDirectory = binding.WorkingDirectory,
            PrepareNativeToolsAsync = (loaded, _) =>
            {
                loads.Add(loaded.ToArray());
                return Task.FromResult<IReadOnlyList<AgentToolDefinition>>(loaded.Contains("mcp:tiny/echo") ? [activate, echo] : [activate]);
            },
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.Deny)),
        }));
        await fixture.StartAsync();
        await fixture.AttachAsync("child", "thread-1", "turn-1", "first");
        var child = await fixture.WaitForViewAsync("child");
        var activation = await fixture.Server.ToolAsync("activate", "activate", "first", "alta",
            new JsonObject { ["args"] = new JsonArray("mcp", "activate", "tiny/echo") }, "child");
        Assert.AreEqual("loaded", Output(activation));
        var state = await fixture.Core.Store.GetStateAsync(child.SessionId);
        CollectionAssert.AreEqual(new[] { "mcp:tiny/echo" }, state!.LoadedTools.ToArray());
        await fixture.FinishChildAsync("child", "first", "first completed");
        await fixture.WaitForHistoryAsync(child, events => events.OfType<AgentSessionUpdateEvent>().Any(e => e.Kind == AgentSessionUpdateKind.Idle));
        await fixture.Server.StartNativeTurnAsync("second", "child");
        var listed = Output(await fixture.Server.ToolAsync("list", "list", "second", "list_tools", [], "child"));
        var result = await fixture.Server.ToolAsync("echo", "echo", "second", "call_tool", Call(echo.Spec.Name), "child");
        await fixture.FinishChildAsync("child", "second", "second completed");
        await fixture.FinishRootAsync();

        Assert.IsEmpty(loads[0]);
        CollectionAssert.AreEqual(new[] { "mcp:tiny/echo" }, loads[1]);
        StringAssert.Contains(listed, echo.Spec.Name);
        Assert.IsFalse(listed.Contains("transient", StringComparison.Ordinal));
        Assert.AreEqual("restored", Output(result));
        var history = await child.GetHistoryAsync();
        Assert.AreEqual(1, history.OfType<AgentRawEvent>().Count(e => e.BackendEventType == "local.toolLoad"));
        fixture.AssertPassiveViews();
    }

    [TestMethod]
    public async Task ChildActivatesAndCallsMcpToolsWithinTheSameTurnUnderItsOwnHostPolicy()
    {
        var owner = Guid.NewGuid();
        var hooks = new ChildHooks();
        var executions = new List<string>();
        var wrapped = new List<string>();
        var echo = Tool("mcp__tiny__echo", (call, _) =>
        {
            executions.Add(call.SessionId);
            return Task.FromResult(Result("echoed"));
        });
        var indexed = echo with { PluginOwner = owner, Spec = echo.Spec with { Exposure = AgentToolExposure.Scripts } };
        var blocked = Tool("mcp__tiny__blocked", Unexpected);
        var disabled = Tool("mcp__private__echo", Unexpected);
        var foreign = Tool("mcp__other__echo", Unexpected);
        var alta = Tool("alta", (call, _) =>
        {
            var plugin = call.RunTools!.ForPlugin(owner)!;
            plugin.Promote([echo, blocked, disabled]);
            call.RunTools.ForPlugin(Guid.NewGuid())!.Promote([foreign]);
            return Task.FromResult(Result(plugin.IsDirect(echo.Spec.Name) ? "available now" : "missing"));
        });

        await using var fixture = new CodexNativeChildFixture((binding, _, _) => Task.FromResult(new AgentSessionCreateOptions
        {
            SessionId = binding.SessionId,
            WorkingDirectory = binding.WorkingDirectory,
            Tools = [alta, indexed, disabled, Tool("write_file", Unexpected)],
            DisabledBuiltInTools = new HashSet<string> { "write_file" },
            DisabledToolPatterns = ["mcp__private__*"],
            ToolInterceptor = hooks,
            CreatePluginToolWrapperAsync = (session, _) => ValueTask.FromResult<AgentPluginToolWrapper>((activation, tool) =>
            {
                if (activation != owner || session != binding.SessionId) return null;
                wrapped.Add(tool.Spec.Name);
                return tool with { PluginOwner = owner };
            }),
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.Deny)),
        }));
        await fixture.StartAsync();
        await fixture.AttachAsync("child", "thread-1", "turn-1", "native");
        var child = await fixture.WaitForViewAsync("child");
        var before = Output(await fixture.Server.ToolAsync("before", "before", "native", "list_tools", [], "child"));
        var activation = await fixture.Server.ToolAsync("activate", "activate", "native", "alta",
            new JsonObject { ["args"] = new JsonArray("mcp", "activate", "tiny") }, "child");
        var after = Output(await fixture.Server.ToolAsync("after", "after", "native", "list_tools", [], "child"));
        var result = await fixture.Server.ToolAsync("echo", "echo", "native", "call_tool", Call(echo.Spec.Name), "child");
        var refused = await fixture.Server.ToolAsync("blocked", "blocked", "native", "call_tool", Call(blocked.Spec.Name), "child");
        var hidden = await fixture.Server.ToolAsync("hidden", "hidden", "native", "call_tool", Call(disabled.Spec.Name), "child");
        await fixture.FinishChildAsync("child", "native", "done");
        await fixture.FinishRootAsync();

        StringAssert.Contains(before, "alta");
        Assert.IsFalse(before.Contains("mcp__", StringComparison.Ordinal));
        Assert.IsFalse(before.Contains("write_file", StringComparison.Ordinal));
        Assert.AreEqual("available now", Output(activation));
        StringAssert.Contains(after, echo.Spec.Name);
        Assert.IsFalse(after.Contains(foreign.Spec.Name, StringComparison.Ordinal));
        Assert.IsFalse(after.Contains(disabled.Spec.Name, StringComparison.Ordinal));
        Assert.AreEqual("echoed", Output(result));
        StringAssert.Contains(Output(refused), "child hook refused");
        StringAssert.Contains(Output(hidden), "not activated");
        CollectionAssert.AreEqual(new[] { child.SessionId }, executions);
        CollectionAssert.AreEqual(new[] { echo.Spec.Name, blocked.Spec.Name }, wrapped);
        CollectionAssert.AreEqual(new[] { "alta", echo.Spec.Name, blocked.Spec.Name }, hooks.Calls.Select(call => call.Invocation.ToolName).ToArray());
        Assert.IsTrue(hooks.Calls.All(call => call.Invocation.SessionId == child.SessionId && call.WorkingDirectory == fixture.ChildPath("child")));
        fixture.AssertPassiveViews();

        static Task<AgentToolResult> Unexpected(AgentToolInvocation _, CancellationToken token)
            => throw new InvalidOperationException("The child ran a disabled or blocked tool.");
    }

    private sealed class ChildHooks : AgentToolInterceptor
    {
        internal List<AgentToolHookCall> Calls { get; } = [];

        public override ValueTask<AgentToolCallDecision> BeforeToolCallAsync(AgentToolHookCall call, CancellationToken cancellationToken)
        {
            Calls.Add(call);
            return ValueTask.FromResult(call.Invocation.ToolName == "mcp__tiny__blocked"
                ? AgentToolCallDecision.Block("child hook refused") : AgentToolCallDecision.Allow);
        }
    }
}
