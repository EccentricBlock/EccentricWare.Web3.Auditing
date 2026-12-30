using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

// What a transaction throws while it is thrown away says nothing about the write, whose outcome is already decided.
#pragma warning disable CA1031

namespace EccentricWare.Web3.Auditing.EntityFrameworkCore;

/// <summary>
/// One PostgreSQL save with <see cref="EfAuditWriterOptions.StrictDurabilityCheck"/>: in one transaction, a read of the three
/// settings that decide whether its COMMIT is durable on this server, the save, and the COMMIT. It runs under the context's
/// execution strategy, because a strategy that retries refuses a transaction started outside it, and may therefore run the whole
/// transaction more than once.
/// </summary>
internal sealed class PostgresSave(DbContext context, int commandTimeoutSeconds)
{
    internal const string ProviderName = "Npgsql.EntityFrameworkCore.PostgreSQL";

    // The functions are named with their schema, so that no function of the same name on the search_path answers instead.
    private const string Settings =
        "SELECT pg_catalog.current_setting('synchronous_commit', true), pg_catalog.current_setting('fsync', true), pg_catalog.current_setting('full_page_writes', true)";

    private bool _saving;
    private bool _commitSent;
    private bool _unverifiedCommitSent;

    /// <summary>
    /// The last attempt that read the settings found them durable, and no attempt had sent a COMMIT without them: a retried block
    /// can find the row that an earlier attempt committed under other settings.
    /// </summary>
    public bool Durable { get; private set; }

    /// <summary>The last attempt's save reported a row written. A save can return having written none.</summary>
    public bool Wrote { get; private set; }

    /// <summary>
    /// The row may be stored, or this attempt's failure may be that it already is: the last attempt reached the save, or some attempt
    /// sent a COMMIT. Otherwise nothing was inserted.
    /// </summary>
    public bool MayHaveStored => _saving || _commitSent;

    // local, remote_write and remote_apply differ from on only in what they wait for on a standby, which is not claimed. A value that
    // is not listed, or none, is not durable.
    internal static bool IsDurable(object? synchronousCommit, object? fsync, object? fullPageWrites) =>
        synchronousCommit is "on" or "local" or "remote_write" or "remote_apply" && fsync is "on" && fullPageWrites is "on";

    public Task RunAsync(CancellationToken ct)
    {
        // EF Core would wrap the save in a savepoint, at two more round trips. Nothing here goes on after a failed save: the whole
        // transaction is thrown away. A pooled context gets its own setting back when it is returned.
        context.Database.AutoSavepointsEnabled = false;
        return context.Database.CreateExecutionStrategy().ExecuteAsync(this, static (save, token) => save.AttemptAsync(token), ct);
    }

    private async Task AttemptAsync(CancellationToken ct)
    {
        _saving = false;
        IDbContextTransaction transaction = await BeginAsync(ct).ConfigureAwait(false);
        try
        {
            // Read at every attempt, in the transaction that saves, and never kept: fsync and full_page_writes can be reloaded at
            // any time and synchronous_commit differs by session, role, database and transaction.
            Durable = await ReadSettingsAsync(transaction, ct).ConfigureAwait(false) && !_unverifiedCommitSent;
            _saving = true;

            // The row stays Added: a retried attempt must send the INSERT again, not commit an empty transaction and call it stored.
            // The transaction is committed also when the save reports no row: what code of the host's did write in it is then there
            // for the writer's read to find.
            Wrote = await context.SaveChangesAsync(acceptAllChangesOnSuccess: false, ct).ConfigureAwait(false) > 0;

            // PostgreSQL answers the COMMIT of a transaction in which a statement has failed by rolling it back, without an error, and
            // code of the host's that runs in this one can swallow such a failure. A savepoint is refused there (and outside a
            // transaction), so it fails in that COMMIT's place. The provider sends it with the COMMIT: no further round trip.
            await transaction.GetDbTransaction().SaveAsync("web3_audit_commit", ct).ConfigureAwait(false);
            _commitSent = true;
            _unverifiedCommitSent |= !Durable;

            // The command timeout does not reach a COMMIT (the provider applies the connection string's), so it is applied here: a
            // COMMIT can wait as long as the INSERT that it used to be part of, for a slow disk or a standby.
            using CancellationTokenSource limit = new(TimeSpan.FromSeconds(commandTimeoutSeconds));
            using CancellationTokenSource either = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
            await transaction.CommitAsync(either.Token).ConfigureAwait(false);
        }
        finally
        {
            // Rolls back what was not committed. A failure here must neither hide the attempt's own failure from the strategy nor
            // turn a commit that succeeded into a failed one.
            try
            {
                await transaction.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Deliberately ignored: see above.
            }
        }
    }

    // BeginTransactionAsync counts an opening of the connection before it starts the transaction and keeps the count when the start
    // then fails (a transaction interceptor that throws, a cancellation before BEGIN), which would keep a pooled context's connection
    // open. It is given back here. An opening that itself fails counts nothing and must not be given back, so a connection that is not
    // open (a retried attempt after a lost one) is opened first: on an open connection the count is taken before anything can fail.
    // EF Core never closes a connection the host opened itself.
    private async Task<IDbContextTransaction> BeginAsync(CancellationToken ct)
    {
        bool reopen = context.Database.GetDbConnection().State != ConnectionState.Open;
        if (reopen)
        {
            await context.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        }

        try
        {
            return await context.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            await CloseQuietlyAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            if (reopen)
            {
                await CloseQuietlyAsync().ConfigureAwait(false);
            }
        }
    }

    // A failure to close must not hide the attempt's own failure from the strategy.
    private async ValueTask CloseQuietlyAsync()
    {
        try
        {
            await context.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Deliberately ignored: see above.
        }
    }

    private async ValueTask<bool> ReadSettingsAsync(IDbContextTransaction transaction, CancellationToken ct)
    {
        // The provider package is not referenced: plain ADO.NET, which Database.SetCommandTimeout does not reach.
        DbCommand command = context.Database.GetDbConnection().CreateCommand();
        await using ConfiguredAsyncDisposable commandDisposal = command.ConfigureAwait(false);
        command.Transaction = transaction.GetDbTransaction();
        command.CommandTimeout = commandTimeoutSeconds;
        command.CommandText = Settings;
        DbDataReader reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await using ConfiguredAsyncDisposable readerDisposal = reader.ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) && IsDurable(reader.GetValue(0), reader.GetValue(1), reader.GetValue(2));
    }
}
