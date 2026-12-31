using CodeAlta.Core.Storage;

namespace CodeAlta.Storage;

internal static class ProfileStorageProvider
{
    // Selection must not depend on config.toml. The provider has to open the profile before that file is read.
    public static IProfileStorage Select(Func<string, string?> getVariable, bool server)
    {
        var variable = server ? "CODEALTA_SERVER_STORAGE" : "CODEALTA_STORAGE";
        var value = getVariable(variable)?.Trim();
        if (string.IsNullOrEmpty(value) || value.Equals("FileSystem", StringComparison.OrdinalIgnoreCase))
            return new FileSystemProfileStorage();
        if (value.Equals("RavenDB", StringComparison.OrdinalIgnoreCase))
            return new RavenDbProfileStorage(getVariable, server);

        throw new IOException($"Unknown profile storage provider in {variable}.");
    }
}
