using CodeAlta.Catalog;
using CodeAlta.Core.Storage;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugins.Tests;

[TestClass]
public sealed class PluginDatabaseTests
{
    [TestMethod]
    public async Task RuntimeKeepsTheApplicationDatabasePrivateAndGivesPluginsSeparateState()
    {
        using var temp = new TestTempDirectory();
        await using var application = CreateApplicationDatabase(temp);
        await using var runtime = new PluginRuntimeManager();
        var started = await runtime.StartAsync(new PluginRuntimeManagerOptions { GlobalRoot = temp.Path, ApplicationDatabase = application, BuiltIns = CreateBuiltIns() });
        Assert.AreSame(application, runtime.ApplicationDatabase);
        var one = started.ActivePlugins.Single(static plugin => plugin.Descriptor.RuntimeKey == "builtin:one").RuntimeContext.Services;
        var two = started.ActivePlugins.Single(static plugin => plugin.Descriptor.RuntimeKey == "builtin:two").RuntimeContext.Services;
        foreach (var type in new[] { typeof(IPluginServices), typeof(NoopPluginServices), one.GetType() })
        {
            Assert.IsNull(type.GetProperty("Database"), type.Name);
            foreach (var property in type.GetProperties())
            {
                Assert.IsFalse(typeof(IApplicationDatabase).IsAssignableFrom(property.PropertyType), property.Name);
                Assert.IsFalse(typeof(IProfileDocuments).IsAssignableFrom(property.PropertyType), property.Name);
            }
        }

        await one.State.WriteJsonAsync(PluginStateScope.User, "visits", 1);
        Assert.AreEqual(1, await one.State.ReadJsonAsync<int>(PluginStateScope.User, "visits"));
        Assert.AreEqual(0, await two.State.ReadJsonAsync<int>(PluginStateScope.User, "visits"));
    }

    [TestMethod]
    public async Task ARuntimeThatNamesAStateRoot_OpensTheDatabaseOfThatRootAndDisposesIt()
    {
        using var temp = new TestTempDirectory();
        var stateRoot = Path.Combine(temp.Path, "dev");
        var runtime = new PluginRuntimeManager();
        await runtime.StartAsync(new PluginRuntimeManagerOptions { GlobalRoot = temp.Path, StateRoot = stateRoot, BuiltIns = CreateBuiltIns() });

        var opened = runtime.ApplicationDatabase!;
        await opened.WriteAsync("test", (_, _) => ValueTask.CompletedTask);
        Assert.AreEqual(Path.Combine(stateRoot, "data", "alta.sqlite3"), opened.DatabasePath);
        Assert.IsFalse(File.Exists(Path.Combine(temp.Path, "data", "alta.sqlite3")), "The developer instance never opens the database of the other instance.");

        await runtime.DisposeAsync();

        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(async () => await opened.WriteAsync("test", (connection, token) => ValueTask.CompletedTask));
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task RejectedRepeatedStart_PreservesOriginalServicesAndDatabaseOwnership(bool borrowFirst, bool borrowSecond)
    {
        using var temp = new TestTempDirectory();
        var firstRoot = Path.Combine(temp.Path, "first");
        var secondRoot = Path.Combine(temp.Path, "second");
        await using var firstBorrowed = borrowFirst ? ApplicationDatabase.Create(new CatalogOptions { GlobalRoot = firstRoot }) : null;
        await using var secondBorrowed = borrowSecond ? ApplicationDatabase.Create(new CatalogOptions { GlobalRoot = secondRoot }) : null;
        var firstServices = new NoopPluginServices(XenoAtom.Logging.LogManager.GetLogger("first"));
        var secondServices = new NoopPluginServices(XenoAtom.Logging.LogManager.GetLogger("second"));
        await using var runtime = new PluginRuntimeManager();
        await runtime.StartAsync(new PluginRuntimeManagerOptions
        {
            GlobalRoot = temp.Path, StateRoot = firstRoot, ApplicationDatabase = firstBorrowed, Services = firstServices,
            SafeMode = true, IsHeadless = true,
        });
        var original = runtime.ApplicationDatabase!;
        try
        {
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => runtime.StartAsync(new PluginRuntimeManagerOptions
            {
                GlobalRoot = temp.Path, StateRoot = secondRoot, ApplicationDatabase = secondBorrowed, Services = secondServices,
                SafeMode = true, IsHeadless = true,
            }).AsTask());

            Assert.AreSame(firstServices, runtime.HostServices);
            Assert.AreSame(original, runtime.ApplicationDatabase);
            Assert.IsTrue(runtime.IsStarted);
            await original.WriteAsync("test", (_, _) => ValueTask.CompletedTask);
            await runtime.DisposeAsync();
            if (borrowFirst)
                await original.WriteAsync("test", (_, _) => ValueTask.CompletedTask);
            else
                await Assert.ThrowsExactlyAsync<ObjectDisposedException>(async () => await original.WriteAsync("test", (_, _) => ValueTask.CompletedTask));
            if (secondBorrowed is not null)
                await secondBorrowed.WriteAsync("test", (_, _) => ValueTask.CompletedTask);
        }
        finally
        {
            await runtime.DisposeAsync();
            // Also release the original if the regression replaced the runtime's owned database.
            if (!borrowFirst) await original.DisposeAsync();
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RejectedStart_DoesNotAcquireADatabaseOrPublishServices(bool closeBeforeFirstStart)
    {
        using var temp = new TestTempDirectory();
        await using var runtime = new PluginRuntimeManager();
        if (closeBeforeFirstStart)
            await runtime.QuiesceAgentEventsAsync();
        else
            await runtime.StartAsync(new PluginRuntimeManagerOptions { GlobalRoot = temp.Path, SafeMode = true, IsHeadless = true });

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => runtime.StartAsync(new PluginRuntimeManagerOptions
        {
            GlobalRoot = temp.Path,
            StateRoot = "\0", // Acquiring this database would throw ArgumentException, before the intended refusal.
            Services = new NoopPluginServices(XenoAtom.Logging.LogManager.GetLogger("rejected")),
        }).AsTask());

        Assert.IsNull(runtime.HostServices);
        Assert.IsNull(runtime.ApplicationDatabase);
    }

    [TestMethod]
    public async Task ARuntime_DoesNotDisposeADatabaseItWasGiven()
    {
        using var temp = new TestTempDirectory();
        await using var application = CreateApplicationDatabase(temp);
        var runtime = new PluginRuntimeManager();
        await runtime.StartAsync(new PluginRuntimeManagerOptions { GlobalRoot = temp.Path, ApplicationDatabase = application, StateRoot = temp.Path, BuiltIns = CreateBuiltIns() });

        await runtime.DisposeAsync();

        await application.WriteAsync("test", (_, _) => ValueTask.CompletedTask);
    }

    private static BuiltInPluginDefinition[] CreateBuiltIns()
        =>
        [
            new() { Id = "one", DisplayName = "One", PluginType = typeof(OnePlugin), Factory = static () => new OnePlugin() },
            new() { Id = "two", DisplayName = "Two", PluginType = typeof(TwoPlugin), Factory = static () => new TwoPlugin() },
        ];

    private static ApplicationDatabase CreateApplicationDatabase(TestTempDirectory temp)
        => new(new ApplicationDatabaseOptions { DatabasePath = Path.Combine(temp.Path, "data", "alta.sqlite3") });

    private sealed class OnePlugin : PluginBase
    {
    }

    private sealed class TwoPlugin : PluginBase
    {
    }
}
