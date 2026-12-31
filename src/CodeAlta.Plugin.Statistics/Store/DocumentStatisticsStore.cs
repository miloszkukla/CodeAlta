using System.Globalization;
using CodeAlta.Catalog;
using CodeAlta.Core.Storage;

namespace CodeAlta.Plugin.Statistics.Store;

internal sealed class DocumentStatisticsStore(IProfileDocuments documents, string root, LocalDays days,
    StatisticsArchiveStore? archives, CancellationToken lifetime) : StatisticsStore(days, archives, lifetime)
{
    private readonly SemaphoreSlim _writer = new(1, 1);

    protected override ValueTask<long?> ReadRevisionAsync(CancellationToken cancellationToken)
        => ReadAsync<long?>(sql => sql.Documents!.Revision, cancellationToken);

    // Reports aggregate quarter-hour facts directly, so a change of time zone only invalidates metadata.
    public override ValueTask RebuildRollupsAsync(CancellationToken cancellationToken = default)
        => SetMetaAsync(new Dictionary<string, string?>
        {
            [RollupVersionKey] = RollupVersion.ToString(CultureInfo.InvariantCulture),
            [RollupTimeZoneKey] = Days.TimeZone.Id,
        }, cancellationToken);

    internal override async ValueTask<T> ReadAsync<T>(Func<SqlSession, T> read, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(read);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(Lifetime, cancellationToken);
        var token = linked.Token;
        return await Task.Run(() =>
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                token.ThrowIfCancellationRequested();
                var transaction = new StatisticsDocuments(documents, root, token);
                using var session = new SqlSession(transaction);
                var result = read(session);
                if (transaction.Current) return result;
            }

            throw new ProfileConflictException();
        }, token).ConfigureAwait(false);
    }

    internal override async ValueTask WriteAsync(Action<SqlSession> write, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(write);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(Lifetime, cancellationToken);
        var token = linked.Token;
        await _writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                var transaction = new StatisticsDocuments(documents, root, token);
                using var session = new SqlSession(transaction);
                write(session);
                token.ThrowIfCancellationRequested();
                transaction.Commit();
            }, token).ConfigureAwait(false);
        }
        finally
        {
            _writer.Release();
        }
    }
}
