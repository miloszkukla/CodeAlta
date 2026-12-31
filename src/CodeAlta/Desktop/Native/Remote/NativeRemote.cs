using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using CodeAlta.Desktop.Fleet;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Desktop.SessionHosts;
using CodeAlta.Orchestration.Hosting;

namespace CodeAlta.Desktop.Native;

/// <summary>One set of machine connections per profile. Closing a viewer leaves remote work running.</summary>
internal sealed class NativeRemote : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();

    internal string Epoch { get; }
    internal SessionHostRegistry Hosts { get; }
    internal DesktopFleetStartup Startup { get; }
    internal MachinesService Machines { get; }
    internal FleetServerService Servers { get; }
    internal Task Ready { get; }
    internal CancellationToken Stopping => _stop.Token;

    internal NativeRemote(CodeAltaHost host, string epoch)
    {
        Epoch = epoch;
        Hosts = new SessionHostRegistry(new LocalSessionHost(host));
        Startup = DesktopFleetStartup.Create(host, Hosts, Environment.MachineName, DesktopCommandLine.Version);
        var fleet = Startup.Fleet;
        Machines = MachinesService.Create(fleet, epoch, host.ProjectCatalog, host.ArtifactBrowser, host.WebPreviews);
        Machines.Node = Startup.Node;
        Servers = new FleetServerService(Startup.Servers, epoch)
        {
            ChooseSavePath = async (title, name, label, extension, token) =>
            {
                if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime windows ||
                    windows.Windows.OfType<LibraryWindow>().FirstOrDefault(w => w.IsActive) is not { } owner) return null;
                var file = await owner.StorageProvider.SaveFilePickerAsync(new()
                {
                    Title = title, SuggestedFileName = name, DefaultExtension = extension,
                    FileTypeChoices = [new FilePickerFileType(label) { Patterns = [$"*.{extension}"] }],
                }).WaitAsync(token);
                return file?.TryGetLocalPath();
            },
            Spaces = host.SpaceCatalog, Fleet = fleet, PersonName = PersonName.ReadOnce(),
            IsPaired = id => fleet.Find(id)?.IsPaired == true, IsReachable = id => fleet.Find(id) is not null,
        };
        // DesktopFleetStartup leaves a local profile offline until the user pairs or joins.
        Ready = Task.Run(async () =>
        {
            await Startup.StartAsync(_stop.Token).ConfigureAwait(false);
            _stop.Token.ThrowIfCancellationRequested();
            Startup.StartRemoteChildren();
        });
    }

    public async ValueTask DisposeAsync()
    {
        using var stop = _stop;
        await using var servers = Startup.Servers;
        await using var node = Startup.Node;
        await using var fleet = Startup.Fleet;
        await using var children = Startup.RemoteChildren;
        await stop.CancelAsync().ConfigureAwait(false);
        try { await Ready.ConfigureAwait(false); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error) { DesktopLogging.ReportFailure(error, "Starting paired machines failed."); }
    }
}
