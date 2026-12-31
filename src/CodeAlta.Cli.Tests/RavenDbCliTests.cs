using CodeAlta.Catalog;

namespace CodeAlta.Cli.Tests;

[TestClass]
public sealed class RavenDbCliTests
{
    private static void ShareProfile(CliTestRoot first, CliTestRoot second)
    {
        var url = Environment.GetEnvironmentVariable("CODEALTA_TEST_RAVENDB_URL");
        var database = Environment.GetEnvironmentVariable("CODEALTA_TEST_RAVENDB_DATABASE");
        if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(database))
            Assert.Inconclusive("Set CODEALTA_TEST_RAVENDB_URL and CODEALTA_TEST_RAVENDB_DATABASE for a local RavenDB test database.");

        Assert.IsTrue(new Uri(url, UriKind.Absolute).IsLoopback);
        var profile = Guid.NewGuid().ToString("N");
        foreach (var root in new[] { first, second })
        {
            root.Variables["CODEALTA_STORAGE"] = "RavenDB";
            root.Variables["CODEALTA_RAVENDB_URL"] = url;
            root.Variables["CODEALTA_RAVENDB_DATABASE"] = database;
            root.Variables["CODEALTA_RAVENDB_PROFILE"] = profile;
        }
    }

    [TestMethod]
    public async Task BookmarksSurviveNewCommandsAtAnotherProfilePath()
    {
        using var first = new CliTestRoot();
        using var second = new CliTestRoot();
        ShareProfile(first, second);

        var provider = new FakeProvider();
        var run = await first.RunAsync(provider, ["run", "--no-plugins", "--format", "jsonl", "hello"]);
        Assert.AreEqual(0, run.ExitCode, run.Stdout + run.Stderr);
        var id = CliStorageTests.SessionIdOf(run);
        var add = await first.RunAsync(provider, ["alta", "--no-plugins", "bookmark", "add", "--session", id, "--label", "From another host"]);
        Assert.AreEqual(0, add.ExitCode, add.Stdout + add.Stderr);
        StringAssert.Contains(add.Stdout, "alta.bookmark.added");

        var list = await second.RunAsync(new FakeProvider(), ["alta", "--no-plugins", "bookmark", "list", "--all"]);
        Assert.AreEqual(0, list.ExitCode, list.Stdout + list.Stderr);
        StringAssert.Contains(list.Stdout, "From another host");
        StringAssert.Contains(list.Stdout, id);
        Assert.IsFalse(File.Exists(new CatalogOptions { GlobalRoot = first.Profile }.ApplicationDatabasePath));
        Assert.IsFalse(File.Exists(new CatalogOptions { GlobalRoot = second.Profile }.ApplicationDatabasePath));
    }
}
