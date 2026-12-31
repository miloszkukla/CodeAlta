using Avalonia.Controls;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Native;

internal sealed partial class NativeServerAdmin
{
    private async Task<IReadOnlyList<LibraryEntry>> TelemetryAsync(CancellationToken token)
    {
        var result = await service.TelemetryAsync(Link, token);
        Check(result.Status);
        var current = result.Telemetry ?? throw new NativeServerException("No telemetry settings available.");
        var info = $"Collector — {current.Endpoint}\n\nProtocol — {current.Protocol}\n\nRoute — {current.Route}\n\nSignals — {Display(current.Signals)}" +
            $"\n\nEnvironment — {current.Environment}\n\nHeaders — {Display(current.Headers.Select(h => h.Name))}\n\nLast changed — {current.UpdatedAt}";
        return [Row("Fleet telemetry", current.Enabled ? "Enabled" : "Disabled", info,
            new LibraryAction("Edit collector…", owner => EditTelemetryAsync(owner, current)))];
    }

    internal static void ValidateTelemetry(FleetTelemetryView current, FleetTelemetryRequest request)
    {
        if (request.Route == "server" && request.Protocol != "http/protobuf")
            throw new NativeServerException("The server route requires HTTP/protobuf.");
        if (request.Enabled && request.Signals.Length == 0) throw new NativeServerException("Select at least one signal.");
        if ((request.Enabled || request.Endpoint != null) &&
            (!Uri.TryCreate(request.Endpoint, UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0 ||
             !(uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback)))
            throw new NativeServerException("Enter an HTTPS collector or a local loopback address without embedded credentials.");
        if (request.Headers.Any(h => h.Value == null) && (request.Endpoint != current.Endpoint ||
            request.Route != current.Route || request.Protocol != current.Protocol))
            throw new NativeServerException("Remove or replace saved header values when changing the destination, protocol or route.");
    }

    private async Task EditTelemetryAsync(LibraryWindow view, FleetTelemetryView current)
    {
        var enabled = new CheckBox { Content = "Send telemetry from the fleet", IsChecked = current.Enabled };
        var endpoint = new TextBox { Text = current.Endpoint };
        var environment = new TextBox { Text = current.Environment, MaxLength = 64 };
        var protocol = Choices(["http/protobuf", "grpc"], current.Protocol);
        var route = Choices(["server", "direct"], current.Route);
        string[] names = ["metrics", "traces", "logs"];
        var signals = names.Select(s => new CheckBox { Content = s, IsChecked = current.Signals.Contains(s) }).ToArray();
        var headers = new StackPanel { Spacing = 6 };
        var edits = new List<(TextBox Name, TextBox Value, CheckBox Remove)>();
        void AddHeader(string? key)
        {
            var name = new TextBox { Text = key, IsReadOnly = key is not null };
            var value = PrivateField();
            var remove = new CheckBox { Content = "Remove header" };
            headers.Children.Add(Field("Header name", name));
            headers.Children.Add(Field(key == null ? "Private value" : "Private value (blank keeps saved value)", value));
            headers.Children.Add(remove);
            edits.Add((name, value, remove));
        }
        foreach (var header in current.Headers) AddHeader(header.Name);
        var add = new Button { Content = "Add header" };
        add.Click += (_, _) => AddHeader(null);
        try
        {
            if (!await AskAsync(view, "Fleet telemetry", "Review", [enabled, Field("Collector endpoint", endpoint), Field("Environment", environment),
                Field("Protocol", protocol), Field("Route", route), Label("Direct sends headers to all machines. Server keeps header values on the server."),
                .. signals, Label("Logs may include file paths and errors."), headers, add])) return;
            var changes = edits.Where(e => e.Remove.IsChecked != true).Select(e =>
                new FleetTelemetryHeaderEdit(Required(e.Name), e.Name.IsReadOnly ? Value(e.Value) : Required(e.Value))).ToArray();
            var request = new FleetTelemetryRequest(epoch, Server.Id, enabled.IsChecked == true, Value(endpoint), Selected(protocol), Selected(route),
                names.Where((_, i) => signals[i].IsChecked == true).ToArray(), changes, Value(environment));
            ValidateTelemetry(current, request);
            if (!await ReviewAsync(view, "Change fleet telemetry", "Sign and apply",
                $"{(request.Enabled ? "Enable" : "Disable")} telemetry · {Display(request.Signals)} · environment {request.Environment}",
                $"{request.Protocol} · {request.Endpoint}\nRoute — {request.Route}",
                $"Headers — {Display(changes.Select(h => $"{h.Name} ({(h.Value == null ? "keep" : "new value")})"))}",
                $"Remove — {Display(edits.Where(e => e.Remove.IsChecked == true).Select(e => e.Name.Text ?? ""))}",
                request.Route == "direct" ? "Every machine receives the header values." : "Only the server holds header values.")) return;
            var fresh = await service.TelemetryAsync(Link, view.Token);
            Check(fresh.Status);
            if (fresh.Telemetry is not { } latest || latest.UpdatedAt != current.UpdatedAt || latest.Endpoint != current.Endpoint ||
                latest.Protocol != current.Protocol || latest.Route != current.Route)
                throw new NativeServerException("Telemetry settings changed while editing. Refresh to review them.");
            Check((await service.SetTelemetryAsync(request, view.Token)).Status);
        }
        finally { foreach (var edit in edits) edit.Value.Text = ""; }
    }
}
