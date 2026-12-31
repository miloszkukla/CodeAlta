using System.Text.Json.Nodes;
using CodeAlta.Codex;

namespace CodeAlta.Agent.Codex.Tests;

[TestClass]
public sealed class CodexNativeAccountUsageTests
{
    [TestMethod]
    [DataRow("descriptor", "relative/profile")]
    [DataRow("runtime", "relative/profile")]
    [DataRow("usage", "relative/profile")]
    [DataRow("descriptor", "~/.codex")]
    [DataRow("runtime", "~/.codex")]
    [DataRow("usage", "~/.codex")]
    public async Task RelativeNativeProfile_IsRejectedAtThePublicBoundaryBeforeAnyConnection(string boundary, string home)
    {
        var connections = 0;
        var options = new CodexModelProviderRuntimeOptions
        {
            ProviderKey = "native", Command = Environment.ProcessPath!, CodexHome = home,
            Connect = (_, _) => { connections++; throw new AssertFailedException("An invalid native profile must not connect."); },
        };

        if (boundary == "descriptor") Assert.ThrowsExactly<ArgumentException>(() => CodexModelProviderRuntime.CreateDescriptor(options));
        else if (boundary == "runtime") Assert.ThrowsExactly<ArgumentException>(() => new CodexModelProviderRuntime(options));
        else await Assert.ThrowsExactlyAsync<ArgumentException>(() => CodexNativeAccountUsage.ReadAsync(options));

        Assert.AreEqual(0, connections);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NativeUsage_UsesTheConfiguredExecutableAndIsolatedProfileWithoutStartingCodingTurns(bool multipleBuckets)
    {
        await using var factory = new ScriptedCodexFactory { Configure = server => server.OnRequest = async (fake, frame) =>
        {
            switch (frame.GetProperty("method").GetString())
            {
                case "account/read":
                    await fake.ReplyAsync(frame, Account("chatgpt"));
                    return true;
                case "account/rateLimits/read":
                    await fake.ReplyAsync(frame, new JsonObject
                    {
                        ["rateLimits"] = Snapshot("legacy", 99),
                        ["rateLimitsByLimitId"] = multipleBuckets ? new JsonObject { ["coding"] = Snapshot("coding", 27), ["review"] = Snapshot("review", 42) } : null,
                    });
                    return true;
                default: return false;
            }
        } };
        var profile = Path.Combine(Path.GetTempPath(), "CodeAlta-native-usage-profile-" + Guid.NewGuid().ToString("N"));

        var reading = await CodexNativeAccountUsage.ReadAsync(factory.CreateOptions(codexHome: profile));

        Assert.AreEqual(AgentSubscriptionUsageReading.Ok, reading.Status);
        Assert.IsNotNull(reading.Usage);
        Assert.AreEqual("pro", reading.Usage.Plan);
        Assert.AreEqual(multipleBuckets ? 6 : 3, reading.Usage.Limits.Count);
        var first = reading.Usage.Limits.Single(limit => limit.Id == (multipleBuckets ? "coding" : "legacy") + ":primary");
        Assert.AreEqual(multipleBuckets ? 27d : 99d, first.UsedPercent);
        Assert.AreEqual("Synthetic quota", first.Name);
        Assert.AreEqual(300L, first.WindowMinutes);
        Assert.AreEqual(DateTimeOffset.FromUnixTimeSeconds(1_760_000_000), first.ResetsAt);
        var secondary = reading.Usage.Limits.Single(limit => limit.Id == (multipleBuckets ? "coding" : "legacy") + ":secondary");
        Assert.AreEqual(8d, secondary.UsedPercent);
        Assert.AreEqual(10_080L, secondary.WindowMinutes);
        var credits = reading.Usage.Limits.Single(limit => limit.Id == (multipleBuckets ? "coding" : "legacy") + ":credits");
        Assert.AreEqual("credits", credits.Unit);
        Assert.AreEqual(10.75d, credits.Remaining);
        Assert.IsTrue(credits.Unlimited);
        if (multipleBuckets)
        {
            Assert.IsFalse(reading.Usage.Limits.Any(limit => limit.Id.StartsWith("legacy:", StringComparison.Ordinal)));
            Assert.AreEqual(42d, reading.Usage.Limits.Single(limit => limit.Id == "review:primary").UsedPercent);
        }
        var process = factory.ProcessOptions.Single();
        Assert.AreEqual(Path.GetFullPath(Environment.ProcessPath!), process.ExecutablePath);
        Assert.AreEqual(profile, process.CodexHome);
        Assert.IsNotNull(process.Environment);
        Assert.IsNull(process.Environment["OPENAI_API_KEY"]);
        Assert.IsNull(process.Environment["CODEX_API_KEY"]);
        Assert.IsNull(process.Environment["CODEX_SQLITE_HOME"]);
        Assert.IsNull(process.WorkingDirectory);
        Assert.IsFalse(process.EnableMultiAgentV2, "Account inspection must not enable harness feature overrides.");
        Assert.IsFalse(Directory.Exists(profile));
        var server = factory.Connections.Single();
        CollectionAssert.AreEqual(new[] { "account/read", "account/rateLimits/read" }, Methods(server));
        await Assert.ThrowsAsync<IOException>(() => server.Client.AccountReadAsync(new()));
    }

    [TestMethod]
    public async Task NativeUsage_HonorsAnExplicitLauncherWithoutInheritingOtherCredentials()
    {
        await using var factory = new ScriptedCodexFactory();
        var options = new CodexModelProviderRuntimeOptions
        {
            ProviderKey = "native",
            Command = Path.Combine(Path.GetTempPath(), "unused-command-" + Guid.NewGuid().ToString("N")),
            ResolveLaunchAsync = (_, _, _) => Task.FromResult(new CodexProcessOptions
            {
                ExecutablePath = Environment.ProcessPath!,
                Environment = new Dictionary<string, string?> { ["CODEX_API_KEY"] = "configured", ["LANG"] = "C" },
            }),
            Connect = factory.CreateOptions().Connect,
        };

        await CodexNativeAccountUsage.ReadAsync(options);

        var environment = factory.ProcessOptions.Single().Environment;
        Assert.IsNotNull(environment);
        Assert.AreEqual("configured", environment["CODEX_API_KEY"]);
        Assert.AreEqual("C", environment["LANG"]);
        Assert.IsNull(environment["OPENAI_API_KEY"]);
        Assert.IsNull(environment["CODEX_SQLITE_HOME"]);
    }

    [TestMethod]
    public async Task NativeUsage_BucketKeysIdentifyUnnamedLimitsAndPreserveFractionalBalances()
    {
        await using var factory = new ScriptedCodexFactory { Configure = server => server.OnRequest = async (fake, frame) =>
        {
            switch (frame.GetProperty("method").GetString())
            {
                case "account/read":
                    await fake.ReplyAsync(frame, Account("chatgpt"));
                    return true;
                case "account/rateLimits/read":
                    await fake.ReplyAsync(frame, new JsonObject
                    {
                        ["rateLimits"] = new JsonObject { ["planType"] = "edu_plus" },
                        ["rateLimitsByLimitId"] = new JsonObject
                        {
                            ["coding"] = Bucket("10.75"),
                            ["review"] = Bucket("20.25"),
                            ["unused"] = Bucket(null),
                        },
                    });
                    return true;
                default: return false;
            }
        } };

        var reading = await CodexNativeAccountUsage.ReadAsync(factory.CreateOptions());
        Assert.IsNotNull(reading.Usage);
        Assert.AreEqual("edu_plus", reading.Usage.Plan);
        Assert.AreEqual(2, reading.Usage.Limits.Count);
        var coding = reading.Usage.Limits.Single(limit => limit.Id == "coding:credits");
        var review = reading.Usage.Limits.Single(limit => limit.Id == "review:credits");
        Assert.AreEqual("coding", coding.Name);
        Assert.AreEqual("review", review.Name);
        Assert.AreEqual(10.75d, coding.Remaining);
        Assert.AreEqual(20.25d, review.Remaining);

        static JsonObject Bucket(string? balance) => new()
        {
            ["credits"] = new JsonObject { ["balance"] = balance, ["unlimited"] = false, ["hasCredits"] = balance is not null },
        };
    }

    [TestMethod]
    [DataRow(null, AgentSubscriptionUsageReading.ToolSignedOut, false)]
    [DataRow("apiKey", AgentSubscriptionUsageReading.Unavailable, false)]
    [DataRow("chatgpt", AgentSubscriptionUsageReading.Unavailable, true)]
    public async Task NativeUsage_DoesNotImportAnotherAccountOrInventMissingLimits(string? account, string expected, bool readsLimits)
    {
        await using var factory = new ScriptedCodexFactory { Configure = server => server.OnRequest = async (fake, frame) =>
        {
            if (frame.GetProperty("method").GetString() == "account/read") { await fake.ReplyAsync(frame, Account(account)); return true; }
            if (frame.GetProperty("method").GetString() == "account/rateLimits/read") { await fake.ReplyAsync(frame, new JsonObject { ["rateLimits"] = new JsonObject() }); return true; }
            return false;
        } };

        var reading = await CodexNativeAccountUsage.ReadAsync(factory.CreateOptions());

        Assert.AreEqual(expected, reading.Status);
        Assert.IsNull(reading.Usage);
        CollectionAssert.AreEqual(readsLimits ? new[] { "account/read", "account/rateLimits/read" } : new[] { "account/read" }, Methods(factory.Connections.Single()));
        await Assert.ThrowsAsync<IOException>(() => factory.Connections.Single().Client.AccountReadAsync(new()));
    }

    [TestMethod]
    public async Task DifferentNativeProfiles_ReadTheirOwnAccountLimitsWithoutSharingAProviderKeyCache()
    {
        await using var first = Factory(11);
        await using var second = Factory(79);
        var firstHome = Path.Combine(Path.GetTempPath(), "CodeAlta-profile-a-" + Guid.NewGuid().ToString("N"));
        var secondHome = Path.Combine(Path.GetTempPath(), "CodeAlta-profile-b-" + Guid.NewGuid().ToString("N"));

        var firstReading = await CodexNativeAccountUsage.ReadAsync(first.CreateOptions(codexHome: firstHome));
        var secondReading = await CodexNativeAccountUsage.ReadAsync(second.CreateOptions(codexHome: secondHome));

        Assert.AreEqual(AgentSubscriptionUsageReading.Ok, firstReading.Status);
        Assert.AreEqual(AgentSubscriptionUsageReading.Ok, secondReading.Status);
        Assert.IsNotNull(firstReading.Usage);
        Assert.IsNotNull(secondReading.Usage);
        Assert.AreEqual(11d, firstReading.Usage.Limits.Single(limit => limit.Id == "profile:primary").UsedPercent);
        Assert.AreEqual(79d, secondReading.Usage.Limits.Single(limit => limit.Id == "profile:primary").UsedPercent);
        Assert.AreEqual(firstHome, first.ProcessOptions.Single().CodexHome);
        Assert.AreEqual(secondHome, second.ProcessOptions.Single().CodexHome);
        CollectionAssert.AreEqual(new[] { "account/read", "account/rateLimits/read" }, Methods(first.Connections.Single()));
        CollectionAssert.AreEqual(new[] { "account/read", "account/rateLimits/read" }, Methods(second.Connections.Single()));
        Assert.IsFalse(Directory.Exists(firstHome));
        Assert.IsFalse(Directory.Exists(secondHome));

        static ScriptedCodexFactory Factory(int used) => new() { Configure = server => server.OnRequest = async (fake, frame) =>
        {
            if (frame.GetProperty("method").GetString() == "account/read") { await fake.ReplyAsync(frame, Account("chatgpt")); return true; }
            if (frame.GetProperty("method").GetString() == "account/rateLimits/read") { await fake.ReplyAsync(frame, new JsonObject { ["rateLimits"] = Snapshot("profile", used) }); return true; }
            return false;
        } };
    }

    [TestMethod]
    public async Task MissingExecutable_ReportsToolMissingWithoutConnectingOrReadingCredentials()
    {
        var connections = 0;
        var missing = Path.Combine(Path.GetTempPath(), "missing-owned-codex-" + Guid.NewGuid().ToString("N"));
        var options = new CodexModelProviderRuntimeOptions { ProviderKey = "native", Command = missing, Connect = (_, _) => { connections++; throw new AssertFailedException("A missing executable must not connect."); } };

        var usage = await CodexNativeAccountUsage.ReadAsync(options);
        await using var runtime = new CodexModelProviderRuntime(options);
        var probe = await runtime.ProbeAsync();

        Assert.AreEqual(AgentSubscriptionUsageReading.ToolMissing, usage.Status);
        Assert.IsNull(usage.Usage);
        Assert.AreEqual(ModelProviderAvailability.Failed, probe.Availability);
        Assert.AreEqual("codex-app-server-not-found", probe.ErrorCategory);
        Assert.AreEqual(0, connections);
    }

    [TestMethod]
    [DataRow("account/read")]
    [DataRow("account/rateLimits/read")]
    public async Task NativeUsage_RpcFailureDisposesItsOwnedProbeWithoutStartingATurn(string failedMethod)
    {
        await using var factory = new ScriptedCodexFactory { Configure = server => server.OnRequest = async (fake, frame) =>
        {
            var method = frame.GetProperty("method").GetString();
            if (method == failedMethod) { await fake.ErrorAsync(frame, -32000, "synthetic probe rejection"); return true; }
            if (method == "account/read") { await fake.ReplyAsync(frame, Account("chatgpt")); return true; }
            return false;
        } };

        await Assert.ThrowsExactlyAsync<CodexRpcException>(() => CodexNativeAccountUsage.ReadAsync(factory.CreateOptions()));

        var server = factory.Connections.Single();
        CollectionAssert.AreEqual(failedMethod == "account/read" ? new[] { "account/read" } : new[] { "account/read", "account/rateLimits/read" }, Methods(server));
        await Assert.ThrowsAsync<IOException>(() => server.Client.AccountReadAsync(new()));
    }

    [TestMethod]
    public async Task NativeUsage_CancellationJoinsItsProbeAndNeverStartsCodingWork()
    {
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var factory = new ScriptedCodexFactory { Configure = server => server.OnRequest = (_, frame) =>
        {
            if (frame.GetProperty("method").GetString() != "account/read") return Task.FromResult(false);
            requested.TrySetResult();
            return Task.FromResult(true);
        } };
        using var cancellation = new CancellationTokenSource();
        var reading = CodexNativeAccountUsage.ReadAsync(factory.CreateOptions(), cancellation.Token);
        await requested.Task.WithinAsync(TestTime.Seconds(5));

        await cancellation.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => reading);

        CollectionAssert.AreEqual(new[] { "account/read" }, Methods(factory.Connections.Single()));
        await Assert.ThrowsAsync<IOException>(() => factory.Connections.Single().Client.AccountReadAsync(new()));
    }

    private static string[] Methods(ScriptedCodexServer server) => server.Frames.Select(frame => frame.GetProperty("method").GetString()!).ToArray();
    private static JsonObject Account(string? type) => new()
    {
        ["requiresOpenaiAuth"] = true,
        ["account"] = type is null ? null : type == "chatgpt" ? new JsonObject { ["type"] = type, ["email"] = "fixture@example.invalid", ["planType"] = "pro" } : new JsonObject { ["type"] = type },
    };
    private static JsonObject Snapshot(string id, int used) => new()
    {
        ["limitId"] = id, ["limitName"] = "Synthetic quota", ["planType"] = "pro",
        ["primary"] = new JsonObject { ["usedPercent"] = used, ["windowDurationMins"] = 300, ["resetsAt"] = 1_760_000_000L },
        ["secondary"] = new JsonObject { ["usedPercent"] = 8, ["windowDurationMins"] = 10_080 },
        ["credits"] = new JsonObject { ["balance"] = "10.75", ["unlimited"] = true, ["hasCredits"] = true },
    };
}
