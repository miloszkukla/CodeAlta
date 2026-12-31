using Avalonia.Controls;
using Avalonia.Interactivity;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Hosting;

namespace CodeAlta.Desktop.Native;

// The list and the controls expose only the fields they display, never the environment of a CLI.
internal sealed record ProviderRow(string Key, string Name, string Badge);

internal sealed partial class ProviderWindow : Window
{
    private readonly GlobalConfigService _config;
    private readonly ProviderLoginService _login;
    private readonly string _epoch;
    private readonly CancellationTokenSource _closed = new();
    private CancellationTokenSource? _signIn;
    private GlobalConfigProvidersResponse? _listing;
    private GlobalConfigProvider? _current;
    private bool _busy;
    private bool _changing;
    private bool _signedIn;
    private bool _wasDefault;
    private GlobalConfigProviderEdit? _initial;

    internal ProviderWindow(GlobalConfigService config, ProviderLoginService login, string epoch)
    {
        _config = config;
        _login = login;
        _epoch = epoch;
        InitializeComponent();
        Opened += (_, _) => _ = RunAsync(() => LoadAsync(null));
        Closed += (_, _) => _closed.Cancel();
        Closing += (_, args) =>
        {
            if (args.CloseReason == WindowCloseReason.OwnerWindowClosing || args.CloseReason == WindowCloseReason.ApplicationShutdown) return;
            if (!_busy && !Dirty) return;
            args.Cancel = true;
            Notice.Text = _busy ? "Wait for the current operation to finish." : "Save or discard your changes before closing.";
        };
        foreach (var box in new[] { ProviderKey, DisplayName, Model, Endpoint, Variable, Secret })
            box.TextChanged += (_, _) => UpdateActions();
        Active.IsCheckedChanged += (_, _) => UpdateActions();
        DefaultProvider.IsCheckedChanged += (_, _) => UpdateActions();
        ClearSecret.IsCheckedChanged += (_, _) => UpdateActions();
        Effort.SelectionChanged += (_, _) => UpdateActions();
        Preset.SelectionChanged += (_, _) => UpdateActions();
        UpdateActions();
    }

    private bool Dirty => _initial is not null &&
        (ReadFields() != _initial || (DefaultProvider.IsChecked == true) != _wasDefault || !string.IsNullOrEmpty(Secret.Text));

    private void UpdateActions()
    {
        if (_changing) return;
        var dirty = Dirty;
        Navigation.IsEnabled = !_busy && !dirty;
        Editor.IsEnabled = !_busy;
        Save.IsEnabled = !_busy && (dirty || _current is null) && _listing is not null && !string.IsNullOrWhiteSpace(ProviderKey.Text);
        Discard.IsVisible = dirty;
        Discard.IsEnabled = !_busy;
        Account.IsEnabled = !dirty;
        Presets.IsEnabled = !dirty;
        AddPreset.IsEnabled = Preset.SelectedIndex >= 0;
        Secret.IsEnabled = _current?.ApiKeySecret is null && ClearSecret.IsChecked != true;
        DefaultProvider.IsEnabled = Active.IsChecked == true;
    }

    private async Task RunAsync(Func<Task> work)
    {
        if (_busy) return;
        _busy = true;
        UpdateActions();
        Notice.Text = "";
        try { await work(); }
        catch (OperationCanceledException) { Notice.Text = "Canceled."; }
        catch (Exception) { Notice.Text = "The provider operation failed. Check the configuration and try again."; }
        finally
        {
            _busy = false;
            UpdateActions();
        }
    }

    private void Reload(object? sender, RoutedEventArgs e) => _ = RunAsync(() => LoadAsync(_current?.Key));
    private void Done(object? sender, RoutedEventArgs e) => Close();

    private async Task LoadAsync(string? key, string? message = null)
    {
        var listing = await Task.Run(() => _config.Providers(new(_epoch)));
        if (listing.Status != "ok")
        {
            Notice.Text = "Unable to load providers. Check config.toml and reload.";
            return;
        }
        _listing = listing;
        var rows = listing.Providers.Select(p => new ProviderRow(p.Key, p.EffectiveName,
            p.Key == listing.DefaultProvider ? "Default" : p.Enabled ? "On" : "Off"))
            .OrderByDescending(row => row.Key == listing.StartingProvider)
            .ThenBy(row => row.Name, StringComparer.OrdinalIgnoreCase).ToList();
        _changing = true;
        Providers.ItemsSource = rows;
        Providers.SelectedItem = rows.Find(row => row.Key == key) ?? rows.FirstOrDefault();
        Preset.ItemsSource = listing.BuiltIn.Select(b => b.Name).ToList();
        _changing = false;
        await EditAsync((Providers.SelectedItem as ProviderRow)?.Key);
        Notice.Text = message ?? (listing.Unsupported.Count > 0 ? "Some provider types are unavailable in this build." : "");
    }

    private void Selected(object? sender, SelectionChangedEventArgs e)
    {
        if (!_changing && Providers.SelectedItem is ProviderRow row) _ = RunAsync(() => EditAsync(row.Key));
    }

    private void Add(object? sender, RoutedEventArgs e)
    {
        if (_listing is null) return;
        Providers.SelectedItem = null;
        _ = RunAsync(() => EditAsync(null));
    }

    private async Task EditAsync(string? key)
    {
        var listing = _listing!;
        var current = _current = listing.Providers.FirstOrDefault(p => p.Key == key);
        _changing = true;
        Editor.IsVisible = true;
        Editor.ScrollToHome();
        Heading.Text = current?.EffectiveName ?? "Add provider";
        Presets.IsVisible = current is null && listing.BuiltIn.Count != 0;
        Preset.SelectedIndex = -1;
        Adapter.ItemsSource = current is null ? listing.TypeDefaults.Select(t => t.Type).ToArray() : new[] { current.Type };
        Adapter.SelectedIndex = 0;
        Adapter.IsEnabled = current is null;
        ProviderKey.Text = current?.Key;
        DisplayName.Text = current?.DisplayName;
        Model.Text = current?.Model;
        Active.IsChecked = current?.Enabled ?? true;
        DefaultProvider.IsChecked = _wasDefault = key is not null && key == listing.DefaultProvider;
        Effort.ItemsSource = new[] { "Default" }.Concat(listing.ReasoningEfforts).Append(current?.ReasoningEffort).OfType<string>().Distinct().ToList();
        Effort.SelectedItem = current?.ReasoningEffort ?? "Default";
        Endpoint.PasswordChar = current?.ApiUrl?.IndexOfAny(['?', '@']) >= 0 ? '●' : '\0';
        Endpoint.Text = current?.ApiUrl;
        Variable.Text = current?.ApiKeyEnv;
        Secret.Text = "";
        Secret.PlaceholderText = current?.HasApiKey == true ? "Saved · Leave blank to keep it" : "Optional";
        ClearSecret.IsChecked = false;
        ClearSecret.IsVisible = current?.HasApiKey == true;
        SecretHint.Text = current?.ApiKeySecret is not null ? "This provider uses a saved secret."
            : "A key entered here is saved in config.toml. Use an environment variable to keep it out of the file.";
        ShowDefaults();
        _initial = ReadFields();
        Account.IsVisible = false;
        _changing = false;
        if (current is not null) await ShowAccountAsync(current);
    }

    private void TypeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_changing) return;
        // Never submit a key typed for a different provider.
        Secret.Text = "";
        ShowDefaults();
        UpdateActions();
    }

    private void ShowDefaults()
    {
        var type = Adapter.SelectedItem as string;
        var defaults = _current?.Defaults ?? _listing?.TypeDefaults.FirstOrDefault(d => d.Type == type)?.Defaults;
        DisplayName.PlaceholderText = defaults?.DisplayName ?? "Provider ID";
        Endpoint.PlaceholderText = defaults?.ApiUrl ?? "Provider default";
        Variable.PlaceholderText = defaults?.ApiKeyEnv ?? "e.g. OPENAI_API_KEY";
        ApiFields.IsVisible = _current?.Plugin is null && type is not ("copilot" or "codex" or "claude-code" or "mistral-vibe");
    }

    // Carry advanced settings through the structured editor. A null API key keeps the stored value.
    internal static GlobalConfigProviderEdit FieldsOf(GlobalConfigProvider? provider) =>
        new(provider?.Key, provider?.Type, provider?.Enabled ?? true, provider?.DisplayName, provider?.Model,
            provider?.ReasoningEffort, provider?.ApiUrl, provider?.ApiKeyEnv, null, false)
        {
            Icon = provider?.Icon, Color = provider?.Color, ModelsOrder = provider?.ModelsOrder,
            AnthropicApiKey = provider?.AnthropicApiKey, PermissionMode = provider?.PermissionMode,
            PreserveUneditedSettings = true,
            MaxConcurrentRequests = provider?.MaxConcurrentRequests, ContextSize = provider?.ContextSize,
        };

    private GlobalConfigProviderEdit ReadFields() => FieldsOf(_current) with
    {
        Key = ProviderKey.Text, Type = Adapter.SelectedItem as string, Enabled = Active.IsChecked == true,
        DisplayName = DisplayName.Text, Model = Model.Text, ReasoningEffort = Effort.SelectedIndex > 0 ? Effort.SelectedItem as string : null,
        ApiUrl = ApiFields.IsVisible ? Endpoint.Text : _current?.ApiUrl,
        ApiKeyEnv = ApiFields.IsVisible ? Variable.Text : _current?.ApiKeyEnv,
        ClearApiKey = ClearSecret.IsChecked == true,
    };

    private void AddBuiltIn(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        var key = _listing!.BuiltIn[Preset.SelectedIndex].Key;
        var result = await Task.Run(() => _config.AddBuiltInProvider(new(_epoch, _listing.Revision, key)));
        await SavedAsync(result, key);
    });

    private void SaveChanges(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        var fields = ReadFields() with { ApiKey = ApiFields.IsVisible && Secret.IsEnabled ? Secret.Text : null };
        var defaultProvider = DefaultProvider.IsChecked == true && fields.Enabled;
        var revision = _listing!.Revision;
        var original = _current?.Key;
        var token = _closed.Token;
        var result = _current?.Plugin is null
            ? await Task.Run(() => _config.SaveProviderAsync(new(_epoch, revision, original, fields, defaultProvider, true), token))
            : await Task.Run(() => _config.SavePluginProviderAsync(new(_epoch, revision, original, fields.Key, fields.Type,
                fields.Enabled, fields.DisplayName, fields.Model, fields.ReasoningEffort, null, defaultProvider)
            {
                Icon = fields.Icon, Color = fields.Color, ModelsOrder = fields.ModelsOrder, PermissionMode = fields.PermissionMode,
                ContextSize = fields.ContextSize, MaxConcurrentRequests = fields.MaxConcurrentRequests,
            }, token));
        await SavedAsync(result, fields.Key!.Trim().ToLowerInvariant());
    });

    private async Task SavedAsync(GlobalConfigSaveResponse result, string key)
    {
        if (result.Status is "ok" or "apply_failed")
        {
            Secret.Text = "";
            await LoadAsync(key, result.Status == "ok" ? "Provider saved." : "Saved. Restart CodeAlta to apply the provider.");
            return;
        }
        Notice.Text = result.Status switch
        {
            "conflict" => "Configuration changed elsewhere. Discard these edits and reload.",
            "invalid" => "Check the provider ID, type and settings. IDs use letters, digits, dashes and underscores.",
            _ => "Could not save this provider. Check that config.toml is writable.",
        };
    }

    private async Task ShowAccountAsync(GlobalConfigProvider provider)
    {
        _signedIn = false;
        var token = _closed.Token;
        if (ConfiguredProviderLogin.SupportsLogin(provider.Type))
        {
            var status = await Task.Run(() => _login.StatusAsync(new(_epoch, provider.Key), token));
            _signedIn = status.SignedIn;
            LoginMode.ItemsSource = status.Modes;
            LoginMode.SelectedIndex = 0;
            LoginMode.IsVisible = !_signedIn && status.Modes.Length > 1;
            AccountStatus.Text = _signedIn ? status.Account ?? "Signed in" : "Not signed in";
        }
        else if (_listing?.PluginTypes?.Any(t => t.Type == provider.Type && t.HasAccount) == true)
        {
            var details = await Task.Run(() => _config.PluginProviderDetailsAsync(new(_epoch, provider.Key, true), token));
            var methods = details.SignInMethods.Where(method => method.TerminalCommand is null)
                .Select(method => new SignInChoice(method.Id, method.Label)).ToList();
            if (methods.Count == 0) return;
            LoginMode.ItemsSource = methods;
            LoginMode.SelectedIndex = 0;
            LoginMode.IsVisible = methods.Count > 1;
            AccountStatus.Text = "Provider account";
        }
        else return;
        Authenticate.Content = _signedIn ? "Sign out" : "Sign in";
        Account.IsVisible = true;
    }

    private sealed record SignInChoice(string Id, string Label)
    {
        public override string ToString() => Label;
    }

    private void CancelSignIn(object? sender, RoutedEventArgs e) => _signIn?.Cancel();

    private void AccessAccount(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        var key = _current!.Key;
        if (_signedIn)
        {
            var result = await Task.Run(() => _login.LogoutAsync(new(_epoch, key), _closed.Token));
            await LoadAsync(key, result.Status == "ok" ? "Signed out." : "Could not sign out.");
            return;
        }

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
        _signIn = cancellation;
        SignInPanel.IsVisible = true;
        SignInHint.Text = "Starting sign-in…";
        var success = false;
        try
        {
            if (LoginMode.SelectedItem is SignInChoice method)
            {
                await foreach (var step in _config.SignInAsync(new(_epoch, key, method.Id), cancellation.Token))
                {
                    if (step.Kind == "prompt") ShowPrompt(step.Url, step.UserCode, step.BrowserOpened);
                    success = step.Kind == "completed" && step.Status == "ok";
                }
            }
            else
            {
                await foreach (var step in _login.LoginAsync(new(_epoch, key, LoginMode.SelectedItem as string), cancellation.Token))
                {
                    if (step.Kind == "prompt") ShowPrompt(step.Url, step.UserCode, step.BrowserOpened);
                    success = step.Kind == "completed" && step.SignedIn;
                }
            }
        }
        finally
        {
            _signIn = null;
            SignInPanel.IsVisible = false;
            SignInHint.Text = "";
        }
        await LoadAsync(key, success ? "Signed in." : cancellation.IsCancellationRequested ? "Sign-in canceled." : "Sign-in failed.");
    });

    private void ShowPrompt(string? address, string? code, bool opened)
    {
        var target = opened ? "Finish signing in using your browser." : address ?? "Open the provider sign-in page.";
        SignInHint.Text = string.IsNullOrEmpty(code) ? target : $"{target}\nDevice code  {code}";
    }
}
