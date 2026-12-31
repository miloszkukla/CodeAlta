using CodeAlta.Core.Storage;

namespace CodeAlta.Plugins.Abstractions;

// The host and built-in Statistics can share a scoped provider without extending the public
// SQLite callback contract. A database with no native document support has no scope.
internal interface IPluginDocumentSource
{
    PluginDocumentScope? DocumentScope { get; }
}

internal sealed record PluginDocumentScope(IProfileDocuments Store, string Root);
