using CodeAlta.Core.Storage;
using CodeAlta.Storage;
using CodeAlta.Testing;

namespace CodeAlta.Plugin.Statistics.Tests;

internal static class StatisticsTestStorage
{
    internal static IDisposable Open(string root, bool ravenDb)
    {
        if (!ravenDb) return ProfileDocuments.Register(root, new InMemoryProfileDocuments());
        var url = Environment.GetEnvironmentVariable("CODEALTA_TEST_RAVENDB_URL");
        var database = Environment.GetEnvironmentVariable("CODEALTA_TEST_RAVENDB_DATABASE");
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(database))
            Assert.Inconclusive("Set CODEALTA_TEST_RAVENDB_URL and CODEALTA_TEST_RAVENDB_DATABASE to a disposable database.");
        Assert.IsTrue(new Uri(url, UriKind.Absolute).IsLoopback);
        var profile = Guid.NewGuid().ToString("N");
        return ProfileStorageProvider.Select(name => name switch
        {
            "CODEALTA_STORAGE" => "RavenDB",
            "CODEALTA_RAVENDB_URL" => url,
            "CODEALTA_RAVENDB_DATABASE" => database,
            "CODEALTA_RAVENDB_PROFILE" => profile,
            _ => null,
        }, server: false).Open(root);
    }
}
