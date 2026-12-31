using CodeAlta.Core.Storage;
using CodeAlta.Storage;

namespace CodeAlta.Server.Hosting;

internal static class ProfileStorage
{
    public static IProfileStorageSession Open(string root, Func<string, string?> getVariable)
        => ProfileStorageProvider.Select(getVariable, server: true).Open(root);
}
