using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Native;

internal sealed partial class NativeExtensions
{
    internal async Task<IReadOnlyList<LibraryEntry>> ServersAsync(CancellationToken token)
    {
        var result = await _mcp.ListAsync(new(_epoch, _project?.Id), token);
        Check(result.Status);
        var entries = new List<LibraryEntry>();
        if (result.PolicyReadError) entries.Add(Note("Policy unreadable", "MCP", "Repair the MCP policy file before editing servers."));
        if (!result.McpEnabled) entries.Add(Note("MCP is disabled", "MCP", "Check the MCP plugin and MCP policy before using servers in a session."));
        if (result.GlobalConfigState == "invalid" || result.ProjectConfigState == "invalid")
            entries.Add(Note("Invalid configuration", "MCP", $"Global · {result.GlobalConfigState}\n\nProject · {result.ProjectConfigState}"));
        foreach (var server in result.Servers) entries.Add(Server(server, result.PolicyReadError));
        foreach (var row in result.Unsupported) entries.Add(Note(row.Key, $"{row.Scope} · Unsupported", $"{row.Source}\n\n{row.Reason.Replace('_', ' ')}"));
        Diagnostics(entries, null, result.Omitted);
        return entries;
    }

    private static string Endpoint(McpServerEntry row) => row.Transport == "Http"
        ? row.Url ?? "" : string.Join(" ", new[] { row.Command }.Concat(row.Arguments)) + $"\n\n{row.WorkingDirectory}";

    private LibraryEntry Server(McpServerEntry row, bool policyError)
    {
        var state = row.Shadowed ? "Shadowed" : State(row.Enabled);
        var actions = new List<LibraryAction>();
        var request = new McpServerLoginRequest(_epoch, _project?.Id, row.Scope, row.Key, row.Origin);
        if (!row.Shadowed)
        {
            if (!policyError && row.DisabledByRepository is null)
                actions.Add(new(Toggle(row.Enabled) + "…", async view =>
                {
                    if (!row.Enabled && !await TrustAsync(view, row, "Enable")) return;
                    var changed = await _mcp.SetEnabledAsync(new(_epoch, _project?.Id, row.Scope, row.Key, !row.Enabled, row.Origin), view.Token);
                    Check(changed.Status, changed.Message);
                }));
            actions.Add(new("Test…", view => ConnectAsync(view, row, request, false)));
            if (row.Transport == "Http")
            {
                actions.Add(new("Sign in…", view => ConnectAsync(view, row, request, true)));
                if (row.Authorized) actions.Add(new("Sign out…", async view =>
                {
                    if (await view.ConfirmAsync($"Remove the saved authorization for {row.Key}?", "Sign out"))
                        Check((await _mcp.LogoutAsync(request, view.Token)).Status);
                }));
            }
            var tools = row.Tools.Where(tool => !tool.Excluded && tool.DisabledByRepository is null).ToArray();
            if (tools.Length > 0 && !policyError) actions.Add(new("Tools…", view => ToolAsync(view, row, tools)));
        }

        if (row.Origin == "CodeAlta" && row.InheritedFrom is null)
        {
            if (!policyError) actions.Add(new("Edit…", view => EditServerAsync(view, row)));
            actions.Add(new("Remove…", async view =>
            {
                if (!await view.ConfirmAsync($"Remove {row.Key} from {row.Scope}? Another definition may take its place.", "Remove")) return;
                var removed = await _mcp.RemoveAsync(new(_epoch, _project?.Id, row.Scope, row.Key, row.Origin), view.Token);
                Check(removed.Status, removed.Message);
            }));
        }
        var detail = new List<string?> { row.Source ?? row.Origin, row.InheritedFrom, Endpoint(row) };
        if (row.DisabledByRepository is not null) detail.Add($"Disabled by {row.DisabledByRepository}");
        if (row.Authorized) detail.Add($"Signed in · {row.AuthorizationExpiresAt?.ToLocalTime()}");
        if (row.Environment.Count > 0) detail.Add("Environment · " + string.Join(", ", row.Environment.Select(v => v.Name)));
        if (row.Headers.Count > 0) detail.Add("Headers · " + string.Join(", ", row.Headers.Select(v => v.Name)));
        if (row.Tools.Count > 0)
        {
            detail.Add($"## Tools  {row.ToolsListedAt?.ToLocalTime()}");
            detail.AddRange(row.Tools.Select(t => $"{t.Name} · {(t.Excluded ? "Excluded" : State(t.Enabled))}  {t.Title}"));
            if (row.ToolsOmitted > 0) detail.Add($"{row.ToolsOmitted} more tools omitted.");
        }
        else if (!row.Shadowed) detail.Add("Test this server to discover its tools.");
        return new(row.Key, $"{state} · {row.Scope} · {row.Transport} · {row.Origin}",
            _ => Task.FromResult(string.Join("\n\n", detail.Where(s => !string.IsNullOrWhiteSpace(s)))), [.. actions]);
    }

    private async Task ToolAsync(LibraryWindow view, McpServerEntry server, McpServerTool[] tools)
    {
        var labels = tools.Select(t => $"{Toggle(t.Enabled)} · {t.Name}").ToArray();
        var choices = Choices(labels, labels[0]);
        if (!await LibraryWindow.AskAsync(view, $"Tools · {server.Key}", Field($"Change {server.Scope} policy", choices), "Apply")) return;
        var tool = tools[choices.SelectedIndex];
        var result = await _mcp.SetToolEnabledAsync(new(_epoch, _project?.Id, server.Scope, server.Key, tool.Name, !tool.Enabled, server.Origin), view.Token);
        Check(result.Status, result.Message);
    }

    private static Task<bool> TrustAsync(LibraryWindow view, McpServerEntry row, string action) =>
        LibraryWindow.AskAsync(view, $"{action} · {row.Key}", Form(
            Label(row.Transport == "Http" ? "This can contact the server and send configured credentials. Continue only if you trust it."
                : "This can run a program with your account’s permissions. Continue only if you trust the command and its configuration."),
            Label($"{row.Scope} · {row.Source ?? row.Origin}"), Label(Endpoint(row)),
            Label(row.ArgumentsRedacted || row.UrlRedacted ? "Some values are hidden." : "")), action);

    private async Task ConnectAsync(LibraryWindow view, McpServerEntry row, McpServerLoginRequest request, bool login)
    {
        if (!await TrustAsync(view, row, login ? "Sign in" : "Test")) return;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(view.Token);
        var message = new SelectableTextBlock { Text = "Connecting…", TextWrapping = TextWrapping.Wrap, MaxLines = 12 };
        var cancel = new Button { Content = "Cancel", IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right };
        var dialog = new Window
        {
            Title = row.Key, Width = 470, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            SizeToContent = SizeToContent.Height, Content = new StackPanel { Margin = new Thickness(18), Spacing = 16, Children = { message, cancel } },
        };
        cancel.Click += (_, _) => dialog.Close();
        dialog.Closed += (_, _) => cancellation.Cancel();
        var shown = dialog.ShowDialog(view);
        var tools = 0;
        try
        {
            if (login)
            {
                await foreach (var update in _mcp.LoginAsync(request, cancellation.Token))
                {
                    if (cancellation.IsCancellationRequested) return;
                    if (update.Kind == "failed") Check(update.Code ?? "login_failed", update.Detail);
                    if (update.Kind == "prompt") message.Text = $"Finish signing in in your browser.\n\n{update.Url}";
                    if (update.Kind == "completed") tools = update.Tools;
                }
            }
            else
            {
                var response = await _mcp.TestAsync(request, cancellation.Token);
                if (cancellation.IsCancellationRequested) return;
                Check(response.Status, response.Detail);
                tools = response.Tools;
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return; }
        finally
        {
            if (dialog.IsVisible) dialog.Close();
            await shown;
        }
        if (!view.Token.IsCancellationRequested) await view.ConfirmAsync($"Connected to {row.Key}. Found {tools} tools.", "OK");
    }
}
