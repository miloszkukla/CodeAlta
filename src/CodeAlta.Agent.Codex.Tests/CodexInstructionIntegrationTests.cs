using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using CodeAlta.Codex;
using static CodeAlta.Agent.Codex.Tests.CodexTurnExecutorTests;

namespace CodeAlta.Agent.Codex.Tests;

[TestClass]
public sealed class CodexInstructionIntegrationTests
{
    [TestMethod]
    public async Task InstalledCli_ChangedInstructionsReachTheModelOnTheSameThread()
    {
        var executable = Environment.GetEnvironmentVariable("CODEALTA_TEST_CODEX_PATH");
        if (string.IsNullOrWhiteSpace(executable)) { Assert.Inconclusive("Set CODEALTA_TEST_CODEX_PATH to run the installed-CLI loopback test."); return; }
        var command = CodexConnectionFactory.ResolveExecutable(executable);
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var endpoint = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/";
        probe.Stop();
        using var listener = new HttpListener();
        listener.Prefixes.Add(endpoint);
        listener.Start();
        using var deadline = new CancellationTokenSource(TestTime.Seconds(45));
        var home = Directory.CreateTempSubdirectory("codealta-codex-instructions-").FullName;
        var prompts = new List<string>();
        var serving = ServeAsync(listener, prompts, deadline.Token);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(home, "config.toml"), $"""
                model_provider = "fixture"
                model = "test-model"
                approval_policy = "never"
                sandbox_mode = "read-only"
                check_for_update_on_startup = false
                [model_providers.fixture]
                name = "Loopback fixture"
                base_url = "{endpoint}v1"
                wire_api = "responses"
                requires_openai_auth = false
                request_max_retries = 0
                stream_max_retries = 0
                [analytics]
                enabled = false
                [feedback]
                enabled = false
                """, deadline.Token);
            await using var executor = new CodexTurnExecutor(new()
            {
                ProviderKey = "codex-server", Command = executable, CodexHome = home,
                ResolveLaunchAsync = (_, _, _) => Task.FromResult(new CodexProcessOptions
                {
                    ExecutablePath = command.FileName, Arguments = command.StartArguments, WorkingDirectory = home, CodexHome = home,
                    Environment = new Dictionary<string, string?>
                    {
                        ["HOME"] = home, ["USERPROFILE"] = home, ["CODEX_SQLITE_HOME"] = null, ["OPENAI_API_KEY"] = null,
                        ["CODEX_API_KEY"] = null, ["OPENAI_BASE_URL"] = null, ["NO_PROXY"] = "127.0.0.1", ["no_proxy"] = "127.0.0.1",
                    },
                }),
            });
            var first = await executor.ExecuteTurnAsync(Request([User("one")]) with
            {
                WorkingDirectory = home, SystemMessage = "system", DeveloperInstructions = "developer", SessionInstructions = "SESSION-A",
            }, static (_, _) => ValueTask.CompletedTask, deadline.Token);
            var second = await executor.ExecuteTurnAsync(Request([User("one"), first.AssistantMessage, User("two")], first) with
            {
                WorkingDirectory = home, SystemMessage = "system", DeveloperInstructions = "developer", SessionInstructions = "SESSION-B",
            }, static (_, _) => ValueTask.CompletedTask, deadline.Token);
            await serving;
            Assert.IsFalse(string.IsNullOrEmpty(first.ProviderSessionId));
            Assert.AreEqual(first.ProviderSessionId, second.ProviderSessionId);
            StringAssert.Contains(prompts[0], "SESSION-A");
            Assert.IsFalse(prompts[0].Contains("SESSION-B", StringComparison.Ordinal));
            StringAssert.Contains(prompts[1], "SESSION-B");
        }
        finally
        {
            await deadline.CancelAsync();
            try { await serving; }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
            finally { Directory.Delete(home, recursive: true); }
        }
    }

    private static async Task ServeAsync(HttpListener listener, List<string> prompts, CancellationToken token)
    {
        while (prompts.Count < 2)
        {
            var context = await listener.GetContextAsync().WaitAsync(token);
            using var response = context.Response;
            if (context.Request.HttpMethod != "POST" || context.Request.Url?.AbsolutePath != "/v1/responses")
            {
                response.StatusCode = 404;
                continue;
            }
            using var body = await JsonDocument.ParseAsync(context.Request.InputStream, cancellationToken: token);
            prompts.Add(string.Join("\n", body.RootElement.GetProperty("input").EnumerateArray()
                .Where(item => item.TryGetProperty("role", out var role) && role.GetString() == "developer")
                .Select(item => item.GetProperty("content").GetRawText())));
            var n = prompts.Count;
            var text = $"Mock response {n}";
            var message = new { type = "message", id = $"msg_{n}", role = "assistant", status = "completed", content = new[] { new { type = "output_text", text } } };
            static string Event(string type, object data) => $"event: {type}\ndata: {JsonSerializer.Serialize(data)}\n\n";
            var events = Event("response.created", new { type = "response.created", response = new { id = $"resp_{n}", status = "in_progress" } })
                + Event("response.output_item.added", new { type = "response.output_item.added", output_index = 0, item = new { message.type, message.id, message.role, status = "in_progress", content = Array.Empty<object>() } })
                + Event("response.output_text.delta", new { type = "response.output_text.delta", item_id = message.id, output_index = 0, content_index = 0, delta = text })
                + Event("response.output_item.done", new { type = "response.output_item.done", output_index = 0, item = message })
                + Event("response.completed", new { type = "response.completed", response = new { id = $"resp_{n}", status = "completed", output = new[] { message }, usage = new { input_tokens = 42, output_tokens = 4, total_tokens = 46 } } });
            var bytes = Encoding.UTF8.GetBytes(events);
            response.ContentType = "text/event-stream";
            response.ContentLength64 = bytes.Length;
            await response.OutputStream.WriteAsync(bytes, token);
        }
    }
}
