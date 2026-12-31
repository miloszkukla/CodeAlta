using CodeAlta.Core.Storage;
using Microsoft.Data.Sqlite;

namespace CodeAlta.Plugins.Abstractions;

// Built-in Statistics has dedicated stores for its relational rollups and native document queries.
// The application host selects one of them. Source plugins only see IPluginDatabase.
internal interface IPluginStorage : IPluginDatabase
{
    string TablePrefix { get; }
    PluginDocumentScope? DocumentScope { get; }
    ValueTask MigrateAsync(int version, PluginDatabaseMigration migrate, CancellationToken cancellationToken = default);
    ValueTask<T> ReadAsync<T>(Func<SqliteConnection, CancellationToken, ValueTask<T>> read, CancellationToken cancellationToken = default);
    ValueTask WriteAsync(Func<SqliteConnection, CancellationToken, ValueTask> write, CancellationToken cancellationToken = default);
}

internal delegate ValueTask PluginDatabaseMigration(SqliteConnection connection, int fromVersion, int toVersion, CancellationToken cancellationToken);
internal sealed record PluginDocumentScope(IProfileDocuments Store, string Root);
