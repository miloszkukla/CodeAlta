using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using CodeAlta.Agent.Runtime;
using CodeAlta.Codex;

namespace CodeAlta.Agent.Codex.Tests;

internal sealed record CodexNativeLiveSettings(string Command, string Home, string? Model)
{
    internal static CodexNativeLiveSettings Require(bool turns)
    {
        var command = Environment.GetEnvironmentVariable("CODEALTA_TEST_CODEX_CLI");
        var home = Environment.GetEnvironmentVariable("CODEALTA_TEST_CODEX_HOME");
        var model = Environment.GetEnvironmentVariable("CODEALTA_TEST_CODEX_MODEL");
        if (string.IsNullOrWhiteSpace(command) || string.IsNullOrWhiteSpace(home))
            Assert.Inconclusive("Set CODEALTA_TEST_CODEX_CLI and CODEALTA_TEST_CODEX_HOME to opt into isolated installed-CLI tests.");
        if (turns && (Environment.GetEnvironmentVariable("CODEALTA_TEST_CODEX_TURN") != "1" || string.IsNullOrWhiteSpace(model)))
            Assert.Inconclusive("Set CODEALTA_TEST_CODEX_MODEL and CODEALTA_TEST_CODEX_TURN=1 to opt into live model turns.");
        Assert.IsTrue(Path.IsPathFullyQualified(home!), "The supplied Codex profile must be an absolute isolated path.");
        var normalized = Path.GetFullPath(home!);
        var defaultHome = Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex"));
        Assert.IsFalse(string.Equals(normalized.TrimEnd(Path.DirectorySeparatorChar), defaultHome.TrimEnd(Path.DirectorySeparatorChar), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal), "The user's default Codex profile must not be used by live tests.");
        Assert.IsTrue(Directory.Exists(normalized), "The parent must prepare the isolated profile; tests never create or authenticate it.");
        return new(command!, normalized, model);
    }

    internal CodexModelProviderRuntimeOptions Options(Func<CodexProcessOptions, CancellationToken, Task<CodexClient>>? connect = null) => new()
    {
        ProviderKey = "native-live", Command = Command, CodexHome = Home, DefaultModelId = Model,
        DefaultReasoningEffort = AgentReasoningEffort.Low, HostPermissionMode = "default", ControlTimeout = TimeSpan.FromSeconds(30), Connect = connect,
    };

    internal async Task VerifyVersionAsync(CancellationToken token)
    {
        using var process = new Process { StartInfo = new(Command) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true } };
        process.StartInfo.Environment["CODEX_HOME"] = Home;
        process.StartInfo.ArgumentList.Add("--version");
        Assert.IsTrue(process.Start());
        try
        {
            var version = await process.StandardOutput.ReadToEndAsync(token);
            var error = process.StandardError.ReadToEndAsync(token);
            await process.WaitForExitAsync(token);
            await error;
            Assert.AreEqual(0, process.ExitCode);
            Assert.AreEqual("codex-cli 0.162.1", version.Trim(), "These live scenarios target the pinned native CLI contract.");
        }
        finally { if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); } }
    }

    internal static Task<CodexClient> ConnectAsync(CodexProcessOptions process, CancellationToken token) => CodexClient.ConnectAsync(process,
        new() { RequestTimeout = TimeSpan.FromSeconds(30) },
        new() { ClientInfo = new() { Name = "codealta", Title = "CodeAlta live acceptance", Version = "1.0" }, Capabilities = new() { ExperimentalApi = true } }, token);
}

internal sealed class CodexNativeLiveFixture : IAsyncDisposable
{
    private readonly List<IDisposable> _subscriptions = [];
    private readonly List<Task> _sends = [];
    private readonly List<(AgentRuntime Runtime, CodexModelProviderRuntime Provider)> _delegates = [];
    private readonly CancellationTokenSource _deadline = new(TimeSpan.FromMinutes(4));
    internal string Root { get; } = Directory.CreateTempSubdirectory("codealta-codex-live-test-").FullName;
    internal string Workspace => Path.Combine(Root, "workspace");
    internal string StateRoot => Path.Combine(Root, "state");
    internal CodexNativeLiveSettings Settings { get; }
    internal ConcurrentQueue<AgentEvent> Events { get; } = new();
    internal ConcurrentQueue<AgentPermissionRequest> Permissions { get; } = new();
    internal ConcurrentQueue<AgentUserInputRequest> Questions { get; } = new();
    internal ConcurrentQueue<CodexProcessOptions> Processes { get; } = new();
    internal ConcurrentQueue<CodexClient> Clients { get; } = new();
    internal ConcurrentQueue<CodexNativeLiveRun> Runs { get; } = new();
    internal CodexModelProviderRuntime Provider { get; private set; } = null!;
    internal AgentRuntime Runtime { get; private set; } = null!;
    internal IAgentSession Session { get; private set; } = null!;
    internal FileSystemAgentSessionStore Store => new(new(StateRoot));
    internal CancellationToken Token => _deadline.Token;
    internal AgentPermissionRequestHandler? Permission { get; set; }
    internal AgentUserInputRequestHandler? Question { get; set; }

    private CodexNativeLiveFixture(CodexNativeLiveSettings settings) { Settings = settings; Directory.CreateDirectory(Workspace); }

    internal static async Task<CodexNativeLiveFixture> StartAsync(IReadOnlyList<AgentToolDefinition>? tools = null, string? instructions = null, AgentNativeChildHost? children = null)
    {
        var fixture = new CodexNativeLiveFixture(CodexNativeLiveSettings.Require(turns: true));
        try
        {
            await fixture.Settings.VerifyVersionAsync(fixture.Token);
            fixture.CreateRuntime();
            fixture.Attach(await fixture.Runtime.CreateSessionAsync(new()
            {
                ProviderKey = "native-live", Model = fixture.Settings.Model, ReasoningEffort = AgentReasoningEffort.Low, WorkingDirectory = fixture.Workspace,
                Tools = tools ?? [], DeveloperInstructions = instructions, InstructionsAlreadyComposed = true, NativeChildren = children,
                OnPermissionRequest = fixture.OnPermissionAsync, OnUserInputRequest = fixture.OnQuestionAsync,
            }, fixture.Token));
            return fixture;
        }
        catch { await fixture.DisposeAsync(); throw; }
    }

    private void CreateRuntime()
    {
        Provider = new(Settings.Options(async (process, token) =>
        {
            Processes.Enqueue(process);
            var client = await CodexNativeLiveSettings.ConnectAsync(process, token);
            Clients.Enqueue(client);
            return client;
        }));
        Runtime = new(new("native-live"), "Codex live acceptance", new()
        {
            StateRootPath = StateRoot, Providers = [new() { Provider = Provider.RuntimeDescriptor, TurnExecutor = Provider.CreateTurnExecutor() }],
        });
    }

    private void Attach(IAgentSession session) { Session = session; _subscriptions.Add(session.Subscribe(Events.Enqueue)); }

    internal void Observe(IAgentSession session) => _subscriptions.Add(session.Subscribe(Events.Enqueue));

    internal AgentRuntime CreateDelegateRuntime()
    {
        var provider = new CodexModelProviderRuntime(Settings.Options(async (process, token) =>
        {
            Processes.Enqueue(process);
            var client = await CodexNativeLiveSettings.ConnectAsync(process, token);
            Clients.Enqueue(client);
            return client;
        }));
        var runtime = new AgentRuntime(new("native-live"), "CodeAlta-created live delegate", new()
        {
            StateRootPath = StateRoot, Providers = [new() { Provider = provider.RuntimeDescriptor, TurnExecutor = provider.CreateTurnExecutor() }],
        });
        _delegates.Add((runtime, provider));
        return runtime;
    }

    internal Task<AgentRunId> SendAsync(string prompt, bool enableUserInput = false)
    {
        var run = new CodexNativeLiveRun();
        Runs.Enqueue(run);
        var sending = Session.SendAsync(new() { Input = AgentInput.Text(prompt), RunLifecycle = run, EnableUserInputTool = enableUserInput }, Token);
        _sends.Add(sending);
        return sending;
    }

    internal async Task<AgentSessionState> StateAsync()
    {
        var state = await Store.GetStateAsync(Session.SessionId, Token);
        Assert.IsNotNull(state);
        return state;
    }

    internal async Task WaitAsync(Func<bool> done, string failure)
    {
        while (!done())
        {
            if (_deadline.IsCancellationRequested) Assert.Fail(failure);
            await Task.Delay(25, Token);
        }
    }

    internal async Task RestartAsync(IReadOnlyList<AgentToolDefinition>? tools = null, string? instructions = null)
    {
        var sessionId = Session.SessionId;
        await Session.DisposeAsync();
        await Runtime.DisposeAsync();
        await Provider.DisposeAsync();
        CreateRuntime();
        Attach(await Runtime.ResumeSessionAsync(sessionId, new()
        {
            ProviderKey = "native-live", Model = Settings.Model, ReasoningEffort = AgentReasoningEffort.Low, WorkingDirectory = Workspace,
            Tools = tools ?? [], DeveloperInstructions = instructions, InstructionsAlreadyComposed = true,
            OnPermissionRequest = OnPermissionAsync, OnUserInputRequest = OnQuestionAsync,
        }, Token));
    }

    internal Task<AgentPermissionDecision> OnPermissionAsync(AgentPermissionRequest request, CancellationToken token)
    {
        Permissions.Enqueue(request);
        return Permission?.Invoke(request, token) ?? Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce));
    }

    internal Task<AgentUserInputResponse> OnQuestionAsync(AgentUserInputRequest request, CancellationToken token)
    {
        Questions.Enqueue(request);
        return Question?.Invoke(request, token) ?? Task.FromResult(new AgentUserInputResponse(request.Form.Prompts.ToDictionary(prompt => prompt.Id, prompt => prompt.Options?.FirstOrDefault()?.Label ?? "live answer")));
    }

    internal static AgentToolDefinition Tool(string name, string description, AgentToolHandler handler, string schema = "{\"type\":\"object\",\"properties\":{}}")
        => new(new(name, description, JsonDocument.Parse(schema).RootElement.Clone()), handler);
    internal static AgentToolResult Result(string text) => new(true, [new AgentToolResultItem.Text(text)]);
    internal static string LastAnswer(IEnumerable<AgentEvent> history) => history.OfType<AgentContentCompletedEvent>().Last(item => item.Kind == AgentContentKind.Assistant).Content;

    public async ValueTask DisposeAsync()
    {
        await _deadline.CancelAsync();
        foreach (var subscription in _subscriptions) subscription.Dispose();
        var failures = new List<Exception>();
        try
        {
            if (Session is not null) await JoinAsync(() => Session.DisposeAsync().AsTask());
            if (Runtime is not null) await JoinAsync(() => Runtime.DisposeAsync().AsTask());
            if (Provider is not null) await JoinAsync(() => Provider.DisposeAsync().AsTask());
            foreach (var owned in _delegates)
            {
                await JoinAsync(() => owned.Runtime.DisposeAsync().AsTask());
                await JoinAsync(() => owned.Provider.DisposeAsync().AsTask());
            }
            foreach (var sending in _sends)
            {
                try { await sending.WaitAsync(TimeSpan.FromSeconds(10)); }
                catch (TimeoutException error) { failures.Add(error); }
                catch (Exception) { /* The scenario awaits its send; cleanup only joins and diagnoses it. */ }
            }
        }
        finally
        {
            var evidence = Root + ".events.txt";
            await File.WriteAllLinesAsync(evidence, Events.Select(item => item switch
            {
                AgentActivityEvent activity => $"{item.SessionId} {item.RunId?.Value} activity {activity.Kind} {activity.Phase} {activity.Name}",
                AgentContentCompletedEvent content => $"{item.SessionId} {item.RunId?.Value} completed {content.Kind} {content.ContentId}",
                AgentSessionUpdateEvent update => $"{item.SessionId} {item.RunId?.Value} update {update.Kind}",
                _ => $"{item.SessionId} {item.RunId?.Value} {item.GetType().Name}",
            }).Concat(Runs.Select(run => $"run {run.RunId?.Value} started={run.Started.Task.IsCompletedSuccessfully} closed={run.Closed.Task.IsCompletedSuccessfully} canceled={run.ExecutionToken.IsCancellationRequested}"))
                .Concat(Permissions.Select(request => "permission " + request.GetType().Name)).Append("questions " + Questions.Count)
                .Concat(failures.Select(error => "cleanup " + error.GetType().Name)));
            Console.WriteLine("Safe live event diagnostics: " + evidence);
            _deadline.Dispose();
            if (failures.Count == 0 && Directory.Exists(Root)) Directory.Delete(Root, true);
        }
        if (failures.Count > 0) throw new AggregateException("The live fixture retained dependencies after bounded cleanup.", failures);

        async Task JoinAsync(Func<Task> dispose)
        {
            try { await dispose().WaitAsync(TimeSpan.FromSeconds(40)); }
            catch (Exception error) { failures.Add(error); }
        }
    }
}

internal sealed class CodexNativeLiveRun : AgentRunLifecycle
{
    internal AgentRunId? RunId { get; private set; }
    internal CancellationToken ExecutionToken { get; private set; }
    internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public override Task StartedAsync(AgentRunId runId, CancellationToken executionToken)
    {
        RunId = runId;
        ExecutionToken = executionToken;
        Started.TrySetResult();
        return Task.CompletedTask;
    }
    public override Task ClosingAsync(AgentRunId runId)
    {
        Assert.AreEqual(RunId, runId);
        Closed.TrySetResult();
        return Task.CompletedTask;
    }
}
