using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodeAlta.Browser.Drivers;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Plugins.Abstractions;
using NeoAstra;

namespace CodeAlta.Desktop.Native;

/// <summary>
/// A single user-opened plugin view. Chromium asks for its files through the driver, without a listener or
/// a desktop bridge. The host chooses the plugin, module generation, instance and connection, never the page.
/// </summary>
internal sealed class NativeCanvasScript : IDisposable
{
    internal const string Document = "https://canvas.invalid/canvas.html";
    private const string Policy = "default-src 'none'; sandbox allow-scripts allow-same-origin; base-uri 'none'; form-action 'none'; " +
        "frame-ancestors 'none'; worker-src 'none'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; " +
        "font-src 'self'; connect-src 'self'; script-src 'self'";
    private readonly DesktopPluginModules _modules;
    private readonly CanvasesService _service;
    private readonly IPluginAppFileService _assets;
    private readonly string _scope;
    private readonly string _epoch;
    private readonly string _instance;
    private readonly Queue<NativeCanvasMessage> _events = [];
    private string _name;
    private readonly Action<CanvasActionResponse> _update;
    private string? _connection;
    private string? _title;
    private string? _badge;
    private int _queuedChars;
    private bool _disposed;
    private bool _overflow;
    private NativeCanvasView _view;

    internal string Title => string.Join("  ·  ", new[] { _name, _title, _badge }.Where(v => !string.IsNullOrWhiteSpace(v)));
    internal string Status { get; private set; }

    internal static DesktopPluginAppFiles LoadAssets(string root) =>
        new(root, NeoAssetManifest.Load(Path.Combine(root, "neoastra-assets.json")));

    internal NativeCanvasScript(NativeCanvases canvases, CanvasOpenResponse content,
        IPluginAppFileService assets, Action<CanvasActionResponse> update)
    {
        _service = canvases.Service;
        _modules = canvases.Modules;
        _assets = assets;
        _epoch = canvases.Epoch;
        _instance = content.InstanceId!;
        var identity = canvases.Identity(_instance);
        _update = update;
        _name = content.Title ?? identity.CanvasId;
        Status = content.StatusText ?? "Interactive plugin canvas";
        var script = content.Script!;
        var prefix = DesktopPluginModules.Prefix + DesktopPluginModules.KeySegment(identity.PluginKey) + "/";
        if (script.StartsWith(prefix, StringComparison.Ordinal) && script.IndexOf('/', prefix.Length) is var end && end > prefix.Length)
            _scope = script[..(end + 1)];
        else throw new InvalidOperationException("The plugin has no available script.");
        _view = new(identity.PluginKey, identity.CanvasId, _instance, identity.SpaceId, identity.ProjectId, identity.SessionId,
            identity.Key, content.Html ?? "", content.Actions, script, content.Input, content.Layout);
        Enqueue(new("view", View: _view));
    }

    internal async ValueTask<BrowserResource?> ResourceAsync(Uri uri, bool document)
    {
        if (uri.Scheme != "https" || uri.Host != "canvas.invalid" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0) return null;
        var path = uri.AbsolutePath;
        if (document)
        {
            if (uri.AbsoluteUri != Document || await _assets.ReadAsync("canvas.html").ConfigureAwait(false) is not { } entry) return null;
            // Trust only the import map of the signed-off frontend asset. No inline plugin script or eval.
            const string tag = "<script type=\"importmap\">";
            var html = Encoding.UTF8.GetString(entry.Content.Span);
            var index = html.IndexOf(tag, StringComparison.Ordinal);
            if (index < 0) return null;
            var start = index + tag.Length;
            var end = html.IndexOf("</script>", start, StringComparison.Ordinal);
            if (end < 0) return null;
            var hash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(html[start..end])));
            return new(entry.Content, entry.ContentType, $"{Policy} 'sha256-{hash}'");
        }
        if (path.StartsWith(_scope, StringComparison.Ordinal))
        {
            var response = _modules.GetResponse(new(uri, "GET", new Dictionary<string, string>(), null, NeoResourceKind.Script, false, default));
            return response is { StatusCode: 200, MimeType: { } mime } ? new(response.Bytes, mime, Policy) : null;
        }
        if ((!path.StartsWith("/assets/", StringComparison.Ordinal) && !path.StartsWith("/lib/", StringComparison.Ordinal)) ||
            path.StartsWith(DesktopPluginModules.AppPrefix, StringComparison.Ordinal)) return null;
        var file = await _assets.ReadAsync(path[1..]).ConfigureAwait(false);
        return file is null ? null : new(file.Content, file.ContentType, Policy);
    }

    internal void Update(CanvasOpenResponse content)
    {
        if (_disposed) return;
        _view = _view with { Html = content.Html ?? "", Actions = content.Actions, Layout = content.Layout, Input = content.Input };
        Enqueue(new("view", View: _view));
    }

    internal void Receive(CanvasEvent change)
    {
        if (_disposed || change.InstanceId != _instance) return;
        if (change.Title is { } title) _name = title;
        if (change.StatusText is { } status) Status = status;
        if (_connection is null || change.Connection != _connection) return;
        if (change.Kind == "rpc" && change.Frames is { } frames)
            Enqueue(new("rpc", Connection: _connection, Frames: frames));
        if (change.Kind == "rpcClosed")
        {
            Enqueue(new("rpcClosed", Connection: _connection, Reason: change.Reason ?? "closed"));
            _connection = null;
        }
    }

    private void Enqueue(NativeCanvasMessage message)
    {
        if (_overflow || _disposed) return;
        _queuedChars += message.View?.Html.Length ?? message.Frames?.Sum(frame => frame.Length) ?? 0;
        if (_events.Count >= DesktopCanvases.MaximumPendingEvents || _queuedChars > DesktopCanvases.MaximumPendingRpcChars)
        {
            _overflow = true;
            return;
        }
        _events.Enqueue(message);
    }

    internal async Task ExchangeAsync(IBrowserPage page, CancellationToken token)
    {
        if (_overflow) throw new InvalidOperationException("Too many pending changes. Reopen this canvas.");
        var messages = JsonSerializer.Serialize(_events.ToArray(), NativeCanvasJson.Default.NativeCanvasMessageArray);
        _events.Clear();
        _queuedChars = 0;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        var answer = await page.EvaluateAsync($"window.codeAltaCanvas({messages})", false, [], limit.Token);
        if (_disposed || token.IsCancellationRequested || page.Url != Document) return;
        if (answer is null || answer.Length > 6 * 1024 * 1024 ||
            JsonSerializer.Deserialize(answer, NativeCanvasJson.Default.NativeCanvasCommandArray) is not { Length: <= 32 } commands)
            throw new InvalidDataException();
        foreach (var command in commands)
        {
            if (_disposed || token.IsCancellationRequested) return;
            var label = command.Value is { Length: > 0 and <= DesktopCanvases.MaximumTitleUnits } value && !value.Any(char.IsControl) ? value : null;
            switch (command.Kind)
            {
                case "title": _title = label; break;
                case "badge": _badge = label; break;
                case "status": Status = label ?? ""; break;
                case "open":
                    var opened = _service.RpcOpen(new(_epoch, _instance));
                    _connection = opened.Connection;
                    Enqueue(new("reply", command.Id, opened.Status, opened.Connection, opened.MaximumFrameBytes));
                    break;
                case "send":
                case "close":
                    var status = "closed";
                    if (_connection is not null && _connection == command.Connection)
                    {
                        if (command.Kind == "send")
                            status = _service.RpcSend(new(_epoch, _instance, _connection, command.Frames)).Status;
                        else
                            status = Disconnect();
                    }
                    Enqueue(new("reply", command.Id, status));
                    break;
                case "action" when _view.Actions:
                    var result = await _service.ActionAsync(new(_epoch, _instance, command.Action, command.Value, command.Values), token);
                    if (!_disposed && !token.IsCancellationRequested) _update(result);
                    break;
            }
        }
    }

    private string Disconnect()
    {
        if (_connection is not { } connection) return "closed";
        _connection = null;
        return _service.RpcClose(new(_epoch, _instance, connection)).Status;
    }

    public void Dispose()
    {
        _disposed = true;
        Disconnect();
        _events.Clear();
    }
}

internal sealed record NativeCanvasView(string PluginKey, string CanvasId, string InstanceId, string? SpaceId,
    string? ProjectId, string? SessionId, string? Key, string Html, bool Actions, string Script, string? Input, string? Layout);

internal sealed record NativeCanvasMessage(string Kind, int Id = 0, string? Status = null, string? Connection = null,
    int MaximumFrameBytes = 0, string[]? Frames = null, string? Reason = null, NativeCanvasView? View = null);

internal sealed record NativeCanvasCommand(string Kind, int Id, string? Connection, string[]? Frames,
    string? Value, string? Action, Dictionary<string, string>? Values);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(NativeCanvasMessage[]))]
[JsonSerializable(typeof(NativeCanvasCommand[]))]
internal sealed partial class NativeCanvasJson : JsonSerializerContext;
