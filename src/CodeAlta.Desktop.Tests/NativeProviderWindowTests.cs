using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using CodeAlta.Agent;
using CodeAlta.Catalog;
using CodeAlta.Desktop.Native;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Hosting;

namespace CodeAlta.Desktop.Tests;

[TestClass]
[DoNotParallelize]
public sealed class NativeProviderWindowTests
{
    private const string Epoch = "native-test";

    [TestMethod]
    public async Task Edit_PreservesTheCliEnvironmentBeyondTheDisplayLimit()
    {
        var root = Directory.CreateTempSubdirectory("alta-native-cli-");
        try
        {
            var options = new CatalogOptions { GlobalRoot = root.FullName };
            var value = new string('a', 1000);
            var model = new string('b', 1000);
            await File.WriteAllTextAsync(options.ConfigPath, $"""
                [providers.claude]
                type = "claude-code"
                enabled = false
                model = "{model}"
                [providers.claude.env]
                EXAMPLE = "{value}"
                """);
            await using var registry = new ModelProviderRegistry();
            var service = new GlobalConfigService(new CodeAltaConfigStore(options), registry, root.FullName, Epoch);
            var listing = service.Providers(new(Epoch));
            var edit = ProviderWindow.FieldsOf(listing.Providers.Single()) with { DisplayName = "Local CLI" };
            Assert.IsNull(edit.Environment);
            var saved = await service.SaveProviderAsync(new(Epoch, listing.Revision, "claude", edit, false, false), CancellationToken.None);
            Assert.AreEqual("ok", saved.Status, saved.Message);
            var contents = await File.ReadAllTextAsync(options.ConfigPath);
            StringAssert.Contains(contents, value);
            StringAssert.Contains(contents, model);
        }
        finally { root.Delete(recursive: true); }
    }

    [TestMethod]
    public Task Editor_HidesTheKeyAndSavesChangesWithoutLosingAdvancedSettings() => NativeUiTest.RunAsync(async () =>
    {
        var root = Directory.CreateTempSubdirectory("alta-native-providers-");
        try
        {
            var options = new CatalogOptions { GlobalRoot = root.FullName };
            await File.WriteAllTextAsync(options.ConfigPath, """
                [providers.local]
                display_name = "Local"
                type = "openai-chat"
                enabled = false
                model = "model-a"
                api_key = "test-key-not-for-display"
                api_url = "http://127.0.0.1:9999/v1"
                network_timeout_seconds = 77
                models_order = "name"
                """);
            await using var registry = new ModelProviderRegistry();
            var service = new GlobalConfigService(new CodeAltaConfigStore(options), registry, root.FullName, Epoch);
            var window = new ProviderWindow(service, new(), Epoch);
            window.Show();
            try
            {
                var editor = window.FindControl<ScrollViewer>("Editor")!;
                var notice = window.FindControl<TextBlock>("Notice")!;
                var save = window.FindControl<Button>("Save")!;
                var key = window.FindControl<TextBox>("Secret")!;
                await WhenAsync(editor, () => editor.IsEnabled);
                Assert.IsTrue(editor.IsVisible, notice.Text);
                Assert.IsTrue(string.IsNullOrEmpty(key.Text));
                Assert.AreNotEqual('\0', key.PasswordChar);
                Assert.IsFalse(save.IsEnabled);
                using var capture = window.CaptureRenderedFrame();
                Assert.IsNotNull(capture);

                window.FindControl<TextBox>("Model")!.Text = "model-b";
                window.FindControl<ToggleSwitch>("Active")!.IsChecked = true;
                window.FindControl<CheckBox>("DefaultProvider")!.IsChecked = true;
                Assert.IsTrue(save.IsEnabled);
                save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WhenAsync(editor, () => editor.IsEnabled);
                var result = service.Providers(new(Epoch));
                Assert.AreEqual("local", result.DefaultProvider, notice.Text);
                var provider = result.Providers.Single();
                Assert.IsTrue(provider.Enabled);
                Assert.AreEqual("model-b", provider.Model);
                Assert.AreEqual("name", provider.ModelsOrder);
                var saved = await File.ReadAllTextAsync(options.ConfigPath);
                StringAssert.Contains(saved, "test-key-not-for-display");
                StringAssert.Contains(saved, "network_timeout_seconds = 77");

                window.FindControl<TextBox>("Model")!.Text = "model-c";
                await WhenAsync(save, () => save.IsEnabled);
                await File.AppendAllTextAsync(options.ConfigPath, "\n# external edit\n");
                save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WhenAsync(editor, () => editor.IsEnabled);
                StringAssert.Contains(notice.Text, "changed elsewhere");
                Assert.AreEqual("model-b", service.Providers(new(Epoch)).Providers.Single().Model);
                window.FindControl<Button>("Discard")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WhenAsync(editor, () => editor.IsEnabled);
                Assert.IsFalse(save.IsEnabled);
            }
            finally { window.Close(); }
        }
        finally { root.Delete(recursive: true); }
    });

    [TestMethod]
    public Task Editor_ShowsTheDevicePromptThenRefreshesTheAccountAfterSignInAndSignOut() => NativeUiTest.RunAsync(async () =>
    {
        var root = Directory.CreateTempSubdirectory("alta-native-login-");
        try
        {
            var options = new CatalogOptions { GlobalRoot = root.FullName };
            await File.WriteAllTextAsync(options.ConfigPath, """
                [providers.xai]
                type = "xai"
                enabled = true
                """);
            await using var registry = new ModelProviderRegistry();
            var store = new CodeAltaConfigStore(options);
            var service = new GlobalConfigService(store, registry, root.FullName, Epoch);
            var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var signedIn = false;
            string? mode = null;
            var login = new ProviderLoginService(new ProviderLoginOperations(
                () => store.LoadGlobalProviderDefinitions(includeDisabled: true),
                async (_, method, prompt, token) =>
                {
                    mode = method;
                    await prompt(new(new Uri("https://example.test/authorize"), "1234-5678", null), token);
                    await complete.Task.WaitAsync(token);
                    signedIn = true;
                    return new(true, "Test account", null, null);
                },
                (_, _) => Task.FromResult(new ProviderLoginStatus(signedIn, signedIn ? "Test account" : null, null, null)),
                (_, _) => { signedIn = false; return Task.FromResult(true); },
                _ => true, _ => false), Epoch);
            var window = new ProviderWindow(service, login, Epoch);
            window.Show();
            try
            {
                var editor = window.FindControl<ScrollViewer>("Editor")!;
                var signIn = window.FindControl<Button>("Authenticate")!;
                var prompt = window.FindControl<SelectableTextBlock>("SignInHint")!;
                await WhenAsync(editor, () => editor.IsEnabled);
                window.FindControl<ComboBox>("LoginMode")!.SelectedItem = "device";
                signIn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WhenAsync(prompt, () => prompt.Text?.Contains("1234-5678", StringComparison.Ordinal) == true);
                Assert.AreEqual("device", mode);
                StringAssert.Contains(prompt.Text!, "https://example.test/authorize");
                complete.SetResult();
                await WhenAsync(editor, () => editor.IsEnabled);
                Assert.AreEqual("Test account", window.FindControl<TextBlock>("AccountStatus")!.Text);
                Assert.AreEqual("Sign out", signIn.Content);
                Assert.IsTrue(string.IsNullOrEmpty(prompt.Text));
                signIn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WhenAsync(editor, () => editor.IsEnabled);
                Assert.IsFalse(signedIn);
                Assert.AreEqual("Sign in", signIn.Content);
            }
            finally
            {
                await login.CloseAsync();
                window.Close();
            }
        }
        finally { root.Delete(recursive: true); }
    });

    private static async Task WhenAsync(AvaloniaObject control, Func<bool> ready)
    {
        if (ready()) return;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Changed(object? sender, AvaloniaPropertyChangedEventArgs args)
        {
            if (ready()) done.TrySetResult();
        }
        control.PropertyChanged += Changed;
        try { await done.Task.WithinAsync(TestTime.Seconds(10)); }
        finally { control.PropertyChanged -= Changed; }
    }
}
