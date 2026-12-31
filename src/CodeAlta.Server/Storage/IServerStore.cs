using CodeAlta.Server.Storage.Documents;
using CodeAlta.Server.Storage.Sqlite;

namespace CodeAlta.Server.Storage;

internal sealed class CoordinatorStoreOptions
{
    public required string DatabasePath { get; init; }
    public bool ReadOnly { get; init; }
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
    public ServerSecretSealer? Sealer { get; init; }
    public Action<string, TimeSpan, bool>? ObserveOperation { get; init; }
}

// All coordinator capabilities share a transaction boundary and one lifecycle.
internal interface IServerStore : ICoordinatorStore, IAccessStore, IAutomationStore, IBudgetStore, IFleetSecretStore,
    IHookStore, IOnCallStore, IPolicyStore, ISignInStore
{
    int WriteQueueDepth { get; }
    Task BackupAsync(string destinationPath, CancellationToken cancellationToken = default);

    static IServerStore Open(CoordinatorStoreOptions options)
        => CoordinatorDocuments.For(options.DatabasePath) is { } documents
            ? new DocumentCoordinatorStore(documents, options)
            : new SqliteCoordinatorStore(new SqliteCoordinatorStoreOptions
            {
                DatabasePath = options.DatabasePath,
                ReadOnly = options.ReadOnly,
                TimeProvider = options.TimeProvider,
                Sealer = options.Sealer,
                ObserveOperation = options.ObserveOperation,
            });
}
