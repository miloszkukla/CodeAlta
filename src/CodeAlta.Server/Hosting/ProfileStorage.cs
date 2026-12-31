using CodeAlta.Core.Storage;
using CodeAlta.Storage;

namespace CodeAlta.Server.Hosting;

internal static class ProfileStorage
{
    public static IProfileStorageSession Open(string root)
        => ProfileStorageProvider.Select(Environment.GetEnvironmentVariable, server: true).Open(root);
}
