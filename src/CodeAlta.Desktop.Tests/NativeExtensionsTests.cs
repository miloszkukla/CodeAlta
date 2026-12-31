using Avalonia.Controls;
using Avalonia.VisualTree;
using CodeAlta.Desktop.Native;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Tests;

[TestClass]
[DoNotParallelize]
public sealed class NativeExtensionsTests
{
    private const string Epoch = "native-extensions";
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public Task Catalog_UsesTheActiveProfileForDiscoveringAndDisablingSkillsAndServers() => NativeUiTest.RunAsync(async () =>
    {
        var root = Directory.CreateTempSubdirectory("alta-native-extensions-");
        try
        {
            var token = TestContext.CancellationToken;
            await using var host = await FleetNodeFixture.CreateHostAsync(root.FullName, new(), false, token);
            var global = host.CatalogOptions.GlobalRoot;
            var options = new DesktopLaunchOptions(root.FullName, global, new(Path.Combine(root.FullName, "project"), null, null, null)) { Profile = global };
            var skills = new SkillsService(host.ProjectCatalog, host.SkillCatalog, null, Epoch);
            var skill = await skills.CreateAsync(new(Epoch, null, "Global", "native-test", "Test the native catalog"), token);
            Assert.AreEqual("ok", skill.Status, skill.Message);
            var mcpFile = Path.Combine(global, "mcp.json");
            File.WriteAllText(mcpFile, """
                {"mcpServers":{
                    "local":{"command":"does-not-run","args":["two words","--token","ARG_SECRET"],"env":{"TOKEN":"ENV_SECRET"}},
                    "remote":{"type":"http","url":"https://example.invalid/mcp?api_key=URL_SECRET","headers":{"Authorization":"Bearer HEADER_SECRET"}}
                }}
                """);
            await using var extensions = new NativeExtensions(host, new GlobalConfigService(), options, Epoch, null);
            var view = extensions.CreateWindow();
            var row = (await extensions.SkillsAsync(false, token)).Single(entry => entry.Title.Contains("native-test", StringComparison.Ordinal));
            StringAssert.Contains(await row.Read(token), "Test the native catalog");
            Assert.IsFalse(row.Actions.Any(action => action.Title.Contains("Project", StringComparison.Ordinal)));
            await row.Actions.Single(action => action.Title == "Disable · Global").Run(view);
            var disabled = (await skills.ListAsync(new(Epoch, null), token)).Skills.Single(entry => entry.Name == "native-test");
            Assert.IsFalse(disabled.EnabledGlobal);

            var plugins = await extensions.PluginsAsync(token);
            Assert.IsTrue(plugins.Any(entry => entry.Title == "Git" && entry.Actions.Any(action => action.Title == "Disable…")));
            var servers = await extensions.ServersAsync(token);
            var local = servers.Single(entry => entry.Title == "local");
            var remote = servers.Single(entry => entry.Title == "remote");
            StringAssert.Contains(await local.Read(token), "does-not-run");
            Assert.IsFalse((await local.Read(token)).Contains("_SECRET", StringComparison.Ordinal));
            Assert.IsFalse((await remote.Read(token)).Contains("_SECRET", StringComparison.Ordinal));
            Assert.IsTrue(remote.Actions.Any(action => action.Title == "Sign in…"));
            Assert.IsFalse(local.Actions.Any(action => action.Title == "Sign in…"));
            await local.Actions.Single(action => action.Title == "Disable…").Run(view);

            var service = new McpServersService(host.ProjectCatalog, Epoch, options.McpHome);
            try
            {
                var response = await service.ListAsync(new(Epoch, null), token);
                Assert.IsFalse(response.Servers.Single(server => server.Key == "local").Enabled);
                foreach (var server in response.Servers)
                {
                    var editor = new NativeExtensions.ServerEditor(server, new ComboBox());
                    var edit = editor.Read();
                    Assert.AreEqual(server.Enabled, edit.Enabled);
                    Assert.IsTrue((edit.Environment ?? edit.Headers)!.All(pair => pair.Value is null));
                    Assert.IsTrue(editor.Fields.GetVisualDescendants().OfType<TextBox>().Any(box => box.PasswordChar != '\0'));
                    var saved = await service.SaveAsync(new(Epoch, null, "Global", server.Key, server.Scope, edit, server.Origin), token);
                    Assert.AreEqual("ok", saved.Status, saved.Message);
                }
                var stored = File.ReadAllText(mcpFile);
                foreach (var value in new[] { "ARG_SECRET", "ENV_SECRET", "URL_SECRET", "HEADER_SECRET", "two words" }) StringAssert.Contains(stored, value);
            }
            finally { await service.CloseAsync(); }
        }
        finally { root.Delete(recursive: true); }
    });
}
