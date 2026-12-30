using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Logging;

// Every catch (Exception) below classifies a failure by where it happened: before the save began (nothing stored), after it began
// (one resolution read), or while cleaning up (ignored, because the receipt is already decided). None hides a failure from the caller:
// each becomes a receipt, and the receipt rules are the contract.
#pragma warning disable CA1031

namespace EccentricWare.Web3.Auditing.EntityFrameworkCore;

/// <summary>
/// Appends each audit event as one row, in its own save on a clean context from the host's factory, outside any business
/// transaction. It is the one writer that can return <see cref="AuditReceiptStatus.Committed"/>, and it reports
/// <see cref="AuditWriterDurability.Durable"/> as a capability, so a host still gates every action on
/// <see cref="AuditReceipt.IsCommittedFor"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>COMMITTED only when durability is established.</b> A successful save returns <see cref="AuditReceiptStatus.Committed"/> only when
/// the writer has verified it or, where the writer makes no check, the host has asserted it. For SQLite it makes three reads on the connection it saves with: <c>synchronous</c> must be 2 (FULL)
/// or 3 (EXTRA), <c>journal_mode</c> must be DELETE, TRUNCATE, PERSIST or WAL (MEMORY, OFF or any other value is not crash safe), and
/// the audit table that the model names must be in the main database, which must be a file (an in-memory database is never durable).
/// A table only in an attached database, or shadowed by a TEMP table or view of the same name, is not in main. In DELETE mode, SQLite's
/// default for a file that nothing has switched to another mode, <c>synchronous</c> must be 3 (EXTRA): the commit there is the
/// removal of the rollback journal, and only EXTRA syncs the directory after it (on Windows SQLite syncs no directory at any level,
/// so prefer WAL there). For PostgreSQL (the provider
/// <c>Npgsql.EntityFrameworkCore.PostgreSQL</c>) with <see cref="EfAuditWriterOptions.StrictDurabilityCheck"/> set, it saves in an
/// explicit transaction and first reads, in that transaction and at every write, three settings: <c>synchronous_commit</c> must be
/// <c>on</c>, <c>local</c>, <c>remote_write</c> or <c>remote_apply</c>, and <c>fsync</c> and <c>full_page_writes</c> must be
/// <c>on</c>. That is a claim about the server it writes to and about no replica. For another provider, and for PostgreSQL without
/// that option (the default), it verifies nothing and returns COMMITTED only when
/// <see cref="EfAuditWriterOptions.AssertDurableCommit"/> is set, on the host's word alone. Otherwise it returns
/// <see cref="AuditReceiptStatus.Accepted"/>. The writer does not check the file system, the disk's write cache or a network file
/// system, and does not see a setting, or the table's place, changed after it was read.
/// </para>
/// <para>
/// <b>Code of the host's on the context can make a receipt claim a row that is not there.</b> A save interceptor that suppresses
/// the save and reports rows written, or deletes the row after it, on any provider, or a command interceptor that suppresses the
/// INSERT (seen on SQLite), leaves no row while the save still looks successful. So does a <c>SaveChangesAsync</c> of the context's
/// own, or a result changed by an interceptor, that reports a row it did not write. The number is EF Core's report and not the
/// database's count of rows: a SQLite trigger that drops the INSERT without an error is not seen, nor is a PostgreSQL trigger or
/// rule that does so when an interceptor suppresses EF Core's concurrency error. With the strict PostgreSQL check, code that runs in the writer's
/// transaction and ends it and begins another, or rolls back to a savepoint of its own taken before the INSERT, does the same, as
/// does a commit interceptor that suppresses the COMMIT or aborts the transaction quietly. The writer detects none of these:
/// register no such interceptor on the audit context.
/// </para>
/// <para>
/// <b>Nor are these seen.</b> A transaction that code of the host's begins in plain SQL on the connection and leaves open takes
/// the row with it, and so does, on PostgreSQL, the rollback of a transaction that the ADO.NET connection was enlisted in without
/// <c>Database.EnlistTransaction</c>; the strict PostgreSQL check refuses both. An interceptor that rewrites the row stores
/// something other than the event, and a resolution read then compares with the rewritten record.
/// </para>
/// <para>
/// <b>Uncertain saves are resolved once.</b> Any exception from the save or, with the strict PostgreSQL check, from its COMMIT (a
/// primary key violation, a timeout, a lost connection, cancellation after the save began), and a save that returns but reports no
/// row written (a result below one from <c>SaveChangesAsync</c>: an interceptor suppressed it, or an override did not call the
/// base), is followed by one read of the row on a
/// fresh context, bounded by <see cref="EfAuditWriterOptions.ResolutionTimeout"/> and never by the caller's token. That read ignores the model's query
/// filters, so a filter cannot hide the stored row from it. A stored record equal to the record of the row
/// as it was saved (the event's canonical record, unless code of the host's rewrote it) is <see cref="AuditReceiptReason.DuplicateRetry"/> (COMMITTED or ACCEPTED as above); a different stored record is
/// <see cref="AuditReceiptStatus.Failed"/> with <see cref="AuditReceiptReason.Conflict"/>; no row, or a read that fails, is
/// <see cref="AuditReceiptStatus.Unknown"/>. An absent row is never FAILED, because the save may have committed. Records are
/// compared, never fingerprints alone. A retry cannot create a second row: it resolves once the database answers, and while the cause
/// persists it can be UNKNOWN again. A missing audit table is one such cause: the save fails, and so does the read, so every write is
/// UNKNOWN until the host has created the schema with its own migrations. A host acts only on a COMMITTED receipt.
/// </para>
/// <para>
/// <b>Nothing stored.</b> A failure before the save began (the factory, the context's first use, which runs the host's
/// <c>OnConfiguring</c> and <c>OnModelCreating</c>, the connection, the transaction, the durability check) is
/// FAILED with <see cref="AuditReceiptReason.StorageUnavailable"/>; a cancelled token before the save began is FAILED with
/// <see cref="AuditReceiptReason.Cancelled"/>; a write beyond the admission limit is FAILED with
/// <see cref="AuditReceiptReason.Saturated"/>, without touching the database. So that a connection that cannot be opened is such a
/// failure for every provider, the writer opens it before the save, with <c>Database.OpenConnectionAsync</c>, which EF Core runs
/// through the context's execution strategy. It closes what it opened, so a pooled context carries no opening into its next use, and it
/// disposes the save's context before any resolution read, so the read does not need a second connection from the pool.
/// </para>
/// <para>
/// <b>A host's retrying execution strategy.</b> The strict PostgreSQL check's transaction runs as one block under the context's
/// strategy, so a strategy that retries may run it again, settings read and INSERT included. Once a COMMIT has been sent the write
/// is never reported FAILED for nothing stored: a retried INSERT that meets the row of the earlier COMMIT is resolved by the read.
/// </para>
/// <para>
/// <b>Misconfiguration throws.</b> An ambient <see cref="Transaction.Current"/> throws <see cref="InvalidOperationException"/>
/// synchronously from <see cref="WriteAsync"/>, before anything is returned. A context from the factory that already has a transaction, a
/// context with changes that are not saved (<c>ChangeTracker.HasChanges()</c>: the audit save would write them too; tracked entities
/// that are unchanged are not changes, and what an interceptor adds later is not looked at), a
/// context that EF Core reports as enlisted in a <c>System.Transactions</c> transaction (<c>Database.EnlistTransaction</c>, looked at
/// after the connection is opened and before the save), a
/// context whose model lacks <see cref="Web3AuditRecord"/> and a context with no provider configured throw
/// <see cref="InvalidOperationException"/> through the returned value task. So does
/// any <see cref="InvalidOperationException"/> from the host's <c>OnConfiguring</c> or <c>OnModelCreating</c>. A
/// <see cref="MissingMemberException"/> from the first use of the context is thrown as it is (a trimmed application with no compiled
/// model can raise one); any other exception there is taken for a failure and not a misconfiguration, and is a receipt. In every case
/// nothing is stored. The writer never creates the schema, migrates or defines a context, and never calls <c>Task.Run</c>.
/// </para>
/// <para>
/// <b>The in-memory provider</b> does not throw. The writer cannot set its command
/// timeout there, so a write that reaches that step is FAILED with <see cref="AuditReceiptReason.StorageUnavailable"/> (or
/// <see cref="AuditReceiptReason.Cancelled"/> if the token was cancelled) and nothing is stored. Other providers that are not
/// relational were not run; if one cannot build the model and reports that as an <see cref="InvalidOperationException"/>, the writer lets it through.
/// </para>
/// <para>
/// <b>Diagnostics.</b> With <see cref="EfAuditWriterOptions.Logger"/> set, it logs a warning for an UNKNOWN receipt, for a write
/// stored without verified durability, for a write refused as saturated and for one refused as
/// <see cref="AuditReceiptReason.StorageUnavailable"/>: at once, then at most once a minute each. The logger
/// runs on the calling thread, after the write has given back its admission place and its connections, so a stuck one holds up its
/// own caller and no other write; only <c>IsEnabled</c> is asked while they are held. A failing logger changes no receipt. No entry
/// holds anything of an event or an exception message.
/// </para>
/// <para>
/// <b>Record column.</b> The <c>record</c> column must store Unicode and compare ordinally and case-sensitively. A non-Unicode column
/// turns non-ASCII text into a replacement character, and every retry of such an event is then reported as a conflict.
/// </para>
/// <para>
/// EF Core is not trim or Native AOT safe, so the constructor carries <see cref="System.Diagnostics.CodeAnalysis.RequiresUnreferencedCodeAttribute"/>
/// and <see cref="System.Diagnostics.CodeAnalysis.RequiresDynamicCodeAttribute"/>.
/// </para>
/// </remarks>
/// <typeparam name="TContext">The host's context type. Its model must include <see cref="Web3AuditRecord"/>.</typeparam>
#pragma warning disable CA1001 // The SemaphoreSlim never creates a wait handle (nothing reads AvailableWaitHandle), so it owns no unmanaged resource and the writer needs no disposal.
public sealed class EfAuditWriter<
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.NonPublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)] TContext> : IAuditWriter
#pragma warning restore CA1001
    where TContext : DbContext
{
    private const string SqliteProviderName = "Microsoft.EntityFrameworkCore.Sqlite";

    private readonly IDbContextFactory<TContext> _factory;
    private readonly SemaphoreSlim _running;
    private readonly int _maxEventBytes;
    private readonly int _maxInFlight;
    private readonly int _commandTimeoutSeconds;
    private readonly int _resolutionTimeoutSeconds;
    private readonly TimeSpan _resolutionTimeout;
    private readonly bool _assertDurableCommit;
    private readonly bool _strictDurabilityCheck;

    // The resolution read, compiled once for each model the factory's contexts have had.
    private readonly ConditionalWeakTable<IModel, Func<TContext, string, string, CancellationToken, Task<string?>>> _recordQueries = [];

    // Null without a logger.
    private readonly EfWriterLog? _log;

    private int _inFlight;

    // The provider of the last context a durability check looked at, kept only for the log.
    private string? _provider;

    /// <summary>Creates a writer. The options are validated and copied.</summary>
    /// <param name="contextFactory">Creates a clean context for each write, on its own connection. It is also used for the resolution read.</param>
    /// <param name="options">The limits, timeouts and identity.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A limit is out of range: <see cref="EfAuditWriterOptions.MaxEventBytes"/> below <see cref="MemoryAuditWriterOptions.MinimumEventBytes"/>, a non-positive <see cref="EfAuditWriterOptions.MaxConcurrentWrites"/>, <see cref="EfAuditWriterOptions.CommandTimeout"/> or <see cref="EfAuditWriterOptions.ResolutionTimeout"/> (or one too large for a timer), or a negative <see cref="EfAuditWriterOptions.MaxWaitingWrites"/>.</exception>
    /// <exception cref="ArgumentException"><see cref="EfAuditWriterOptions.WriterId"/> violates the identifier allowlist.</exception>
    [RequiresUnreferencedCode("EF Core is not trim safe. A Native AOT host needs a compiled model.")]
    [RequiresDynamicCode("EF Core is not Native AOT safe. A Native AOT host needs a compiled model.")]
    public EfAuditWriter(IDbContextFactory<TContext> contextFactory, EfAuditWriterOptions options)
    {
        ArgumentNullException.ThrowIfNull(contextFactory);
        ArgumentNullException.ThrowIfNull(options);

        // Read each option once: the values are validated and used from these locals.
        string? writerId = options.WriterId;
        int maxEventBytes = options.MaxEventBytes;
        int maxConcurrentWrites = options.MaxConcurrentWrites;
        int maxWaitingWrites = options.MaxWaitingWrites;
        TimeSpan commandTimeout = options.CommandTimeout;
        TimeSpan resolutionTimeout = options.ResolutionTimeout;
        ILogger? logger = options.Logger;
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEventBytes, MemoryAuditWriterOptions.MinimumEventBytes, nameof(options.MaxEventBytes));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxConcurrentWrites, nameof(options.MaxConcurrentWrites));
        ArgumentOutOfRangeException.ThrowIfNegative(maxWaitingWrites, nameof(options.MaxWaitingWrites));
        CheckTimeout(commandTimeout, nameof(options.CommandTimeout));
        CheckTimeout(resolutionTimeout, nameof(options.ResolutionTimeout));
        WriterId = writerId is null
            ? string.Concat("ef:", Guid.NewGuid().ToString("N"))
            : AuditFieldRules.RequiredIdentifier(writerId, nameof(options.WriterId));

        _factory = contextFactory;
        _maxEventBytes = maxEventBytes;
        _maxInFlight = (int)Math.Min((long)maxConcurrentWrites + maxWaitingWrites, int.MaxValue);
        _running = new SemaphoreSlim(maxConcurrentWrites, maxConcurrentWrites);
        _commandTimeoutSeconds = WholeSeconds(commandTimeout);
        _resolutionTimeoutSeconds = WholeSeconds(resolutionTimeout);
        _resolutionTimeout = resolutionTimeout;
        _assertDurableCommit = options.AssertDurableCommit;
        _strictDurabilityCheck = options.StrictDurabilityCheck;
        _log = logger is null ? null : new EfWriterLog(logger, options.TimeProvider, WriterId);
    }

    /// <summary>
    /// The identity stamped on every receipt this writer issues. It also implements <see cref="IAuditWriter.WriterId"/>, so a host
    /// that holds the writer as an <see cref="IAuditWriter"/> reads the same value.
    /// </summary>
    public string WriterId { get; }

    /// <summary>
    /// Always <see cref="AuditWriterDurability.Durable"/>: a capability, not a promise about one write. The writer cannot know its
    /// provider without creating a context, so it reports the level it can reach and returns COMMITTED only for a write whose
    /// durability it verified or, where it makes no check, the host asserted. A host gates each action on
    /// <see cref="AuditReceipt.IsCommittedFor"/>. This implements
    /// <see cref="IAuditWriter.Durability"/>.
    /// </summary>
    public AuditWriterDurability Durability => AuditWriterDurability.Durable;

    // The number of writes admitted and not finished. Tests read it to know that every waiter has arrived.
    internal int InFlightWrites => Volatile.Read(ref _inFlight);

    /// <summary>
    /// Stores the event as one row, unless an identical row is already stored, and returns one receipt. The receipt rules are on the
    /// type.
    /// </summary>
    /// <param name="entry">The immutable event to append.</param>
    /// <param name="cancellationToken">
    /// Abandons the write before the save begins (FAILED, <see cref="AuditReceiptReason.Cancelled"/>). Once the save has begun, a
    /// cancelled token cannot say whether the row landed, so the writer resolves it with one read that ignores this token.
    /// </param>
    /// <returns>A receipt bound to this writer and the exact event.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="entry"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// An ambient <see cref="Transaction.Current"/> exists: thrown synchronously, before anything is returned. Also, through the returned
    /// task: the factory returned a context that already has a transaction, or has changes that are not saved, or is one that EF Core reports as enlisted in a
    /// <c>System.Transactions</c> transaction (<c>Database.EnlistTransaction</c>), the context's model lacks <see cref="Web3AuditRecord"/>, the context has no provider configured, or the host's <c>OnConfiguring</c> or <c>OnModelCreating</c> threw it. Nothing was stored.
    /// </exception>
    /// <exception cref="MissingMemberException">Through the returned task: the first use of the context raised it, as it can in a trimmed application with no compiled model. Nothing was stored.</exception>
    public ValueTask<AuditReceipt> WriteAsync(Web3AuditEvent entry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);

        // An independent audit write must not join the caller's transaction: a rollback would silently discard the evidence. This is a
        // misconfiguration, so it is loud, and it is checked before anything else (the check reads the caller's flow, so it is synchronous).
        if (Transaction.Current is not null)
        {
            throw new InvalidOperationException("An ambient System.Transactions transaction is active. An independent audit write must not join it. Write the audit outside the TransactionScope, or use StageWeb3Audit inside it.");
        }

        return WriteCoreAsync(entry, cancellationToken);
    }

    private async ValueTask<AuditReceipt> WriteCoreAsync(Web3AuditEvent entry, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            return Receipt(AuditReceiptStatus.Failed, AuditReceiptReason.Cancelled, entry);
        }

        if (entry.GetCanonicalEncodedSize() > _maxEventBytes)
        {
            return Receipt(AuditReceiptStatus.Failed, AuditReceiptReason.EventTooLarge, entry);
        }

        // Admission costs one compare-and-swap: a refused write builds nothing and touches no database.
        if (!TryAdmit())
        {
            _log?.Saturated();
            return Receipt(AuditReceiptStatus.Failed, AuditReceiptReason.Saturated, entry);
        }

        AuditReceipt receipt;
        try
        {
            try
            {
                await _running.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return Receipt(AuditReceiptStatus.Failed, AuditReceiptReason.Cancelled, entry);
            }

            try
            {
                receipt = await WriteAdmittedAsync(entry, ct).ConfigureAwait(false);
            }
            finally
            {
                _running.Release();
            }
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
        }

        // Logged once the write has given its places back, so that a stuck sink holds up this caller and no other write. This
        // writer answers ACCEPTED only when durability is not verified.
        if (_log is not null)
        {
            if (receipt.Status == AuditReceiptStatus.Accepted)
            {
                _log.DurabilityNotVerified(_provider);
            }
            else if (receipt.Status == AuditReceiptStatus.Unknown)
            {
                _log.Unknown();
            }
            else if (receipt.Reason == AuditReceiptReason.StorageUnavailable)
            {
                _log.StorageUnavailable();
            }
        }

        return receipt;
    }

    private async ValueTask<AuditReceipt> WriteAdmittedAsync(Web3AuditEvent entry, CancellationToken ct)
    {
        TContext context;
        try
        {
            context = await _factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return NothingStored(entry, ex, ct);
        }

        // Both are set once the save is about to begin, and read after the context is released if the save then fails. The first is
        // the row and, once the save has thrown while warnings are wanted, the exception with it: one slot, so that a writer that
        // wants none carries nothing more across its awaits and allocates nothing for the log. The row's record is read only when
        // the outcome is resolved, so that a record a host's interceptor rewrote is compared as it was saved.
        object unsettled;
        bool durable = false;

        // PostgreSQL with the strict check only: it checks and saves in one transaction, and says afterwards what a failure may have
        // left behind.
        PostgresSave? postgres = null;
        try
        {
            // The first use of the context: EF Core runs the host's OnConfiguring and OnModelCreating here and not in the factory, so
            // a failure of theirs stored nothing. An InvalidOperationException is how a misconfiguration shows and a
            // MissingMemberException is how trimming can, which no retry mends: both stay loud.
            try
            {
                if (context.Database.CurrentTransaction is not null)
                {
                    throw new InvalidOperationException("The context from the factory already has a transaction. An independent audit write needs a clean context outside any business transaction.");
                }

                if (context.Model.FindEntityType(typeof(Web3AuditRecord)) is null)
                {
                    throw new InvalidOperationException("The context's model does not include Web3AuditRecord. Call modelBuilder.AddWeb3Auditing() in OnModelCreating.");
                }

                // The audit save writes whatever the context tracks as changed, so a factory's unsaved changes would be committed with
                // the row. HasChanges detects changes first exactly when the save would; a context that only tracks unchanged entities passes.
                if (context.ChangeTracker.HasChanges())
                {
                    throw new InvalidOperationException("The context from the factory has changes that are not saved, which the audit save would write with the audit row. An independent audit write needs a clean context: return a new or pooled one for every call.");
                }
            }
            catch (Exception ex) when (ex is not (InvalidOperationException or MissingMemberException))
            {
                return NothingStored(entry, ex, ct);
            }

            // Everything up to the save is pre-dispatch: a failure here stored nothing. The row is built once; its record text is
            // what a resolution read compares against.
            try
            {
                context.Database.SetCommandTimeout(_commandTimeoutSeconds);

                // A host's Always would put the one INSERT in a transaction, whose BEGIN (SQLite) and COMMIT (PostgreSQL) the command
                // timeout does not reach. A pooled context gets the host's setting back when it is returned, as for the timeout.
                // Not Never: code of the host's may add rows to this save, which must be stored with the audit row or not at all. EF Core
                // then starts a transaction, which only the connection string's timeout bounds: a documented limit.
                context.Database.AutoTransactionBehavior = AutoTransactionBehavior.WhenNeeded;

                // Opened here and not by the save, so that a connection that cannot be had stored nothing. EF Core runs this call
                // through the context's execution strategy, so a host that retries keeps its retries of the opening.
                await context.Database.OpenConnectionAsync(ct).ConfigureAwait(false);

                // Read once: EF Core builds the name anew at every reading.
                string? provider = context.Database.ProviderName;
                if (_log is not null)
                {
                    _provider = provider;
                }

                if (_strictDurabilityCheck && string.Equals(provider, PostgresSave.ProviderName, StringComparison.Ordinal))
                {
                    postgres = new PostgresSave(context, _commandTimeoutSeconds);
                }
                else
                {
                    durable = await IsDurableAsync(context, provider, ct).ConfigureAwait(false);
                }

                Web3AuditRecord row = Web3AuditRecord.From(entry);
                context.Set<Web3AuditRecord>().Add(row);
                unsettled = row;
                ct.ThrowIfCancellationRequested();
            }
            catch (Exception ex)
            {
                return NothingStored(entry, ex, ct);
            }

            // A transaction the context is enlisted in would take the row with its rollback, whatever the save reported. Looked at
            // after the opening, so that an enlistment made as the connection opened is seen too, and outside the catch above, which
            // would report this misconfiguration as a storage failure.
            if (context.Database.GetEnlistedTransaction() is not null)
            {
                throw new InvalidOperationException("The context from the factory is enlisted in a System.Transactions transaction. An independent audit write must not join it. Return a context on a connection of its own that is not enlisted.");
            }

            try
            {
                bool wrote;
                if (postgres is null)
                {
                    wrote = await context.SaveChangesAsync(ct).ConfigureAwait(false) > 0;
                }
                else
                {
                    await postgres.RunAsync(ct).ConfigureAwait(false);
                    durable = postgres.Durable;
                    wrote = postgres.Wrote;
                }

                // A save can return having written nothing: an interceptor suppressed it, or the context's own SaveChangesAsync did
                // not call the base. Its return is then no evidence of a row, and the read below decides.
                if (wrote)
                {
                    return Receipt(durable ? AuditReceiptStatus.Committed : AuditReceiptStatus.Accepted, AuditReceiptReason.Retained, entry);
                }
            }
            catch (Exception ex)
            {
                if (postgres is not null)
                {
                    // The transaction or the settings check failed and no attempt got further: nothing was inserted.
                    if (!postgres.MayHaveStored)
                    {
                        return NothingStored(entry, ex, ct);
                    }

                    durable = postgres.Durable;
                }

                // The save began, so the row may or may not be stored: resolved below.
                if (_log is not null && _log.Enabled())
                {
                    unsettled = new FailedSave((Web3AuditRecord)unsettled, ex);
                }
            }
        }
        finally
        {
            // The opening above is matched by a closing. EF Core counts openings, and a pooled context returned asynchronously keeps the
            // count, so an unmatched one would keep that context's connection open after every later query. Closing a connection that
            // was never opened does nothing.
            await CloseConnectionQuietlyAsync(context).ConfigureAwait(false);
            await DisposeQuietlyAsync(context).ConfigureAwait(false);
        }

        // One portable rule resolves every exception from the save, and a save that reported no row written. The save's context and its
        // connection are released by now, so the read does not need a second one.
        return await ResolveAsync(entry, unsettled, durable).ConfigureAwait(false);
    }

    // One read of the stored record for this key, on a fresh context, bounded by its own timeout and not by the caller's token.
    private async ValueTask<AuditReceipt> ResolveAsync(Web3AuditEvent entry, object unsettled, bool durable)
    {
        try
        {
            using CancellationTokenSource timeout = new(_resolutionTimeout);
            TContext read = await _factory.CreateDbContextAsync(timeout.Token).ConfigureAwait(false);
            string? stored;
            try
            {
                read.Database.SetCommandTimeout(_resolutionTimeoutSeconds);
                stored = await _recordQueries
                    .GetValue(read.Model, static _ => AuditCompiledQueries<TContext>.Record())(read, entry.Scope, entry.EventId, timeout.Token)
                    .ConfigureAwait(false);
            }
            finally
            {
                await DisposeQuietlyAsync(read).ConfigureAwait(false);
            }

            if (stored is null)
            {
                _log?.Note((unsettled as FailedSave)?.Error, resolutionError: null);
                return Receipt(AuditReceiptStatus.Unknown, AuditReceiptReason.None, entry);
            }

            Web3AuditRecord row = unsettled as Web3AuditRecord ?? ((FailedSave)unsettled).Row;
            return string.Equals(stored, row.Record, StringComparison.Ordinal)
                ? Receipt(durable ? AuditReceiptStatus.Committed : AuditReceiptStatus.Accepted, AuditReceiptReason.DuplicateRetry, entry)
                : Receipt(AuditReceiptStatus.Failed, AuditReceiptReason.Conflict, entry);
        }
        catch (Exception ex)
        {
            _log?.Note((unsettled as FailedSave)?.Error, ex);
            return Receipt(AuditReceiptStatus.Unknown, AuditReceiptReason.None, entry);
        }
    }

    // Whether a successful save is a durable commit. SQLite: verified on the open connection, which the save will use. Another
    // provider, PostgreSQL without the strict check included (with it the check is in PostgresSave): only when the host asserted it.
    private async ValueTask<bool> IsDurableAsync(TContext context, string? provider, CancellationToken ct)
    {
        if (!string.Equals(provider, SqliteProviderName, StringComparison.Ordinal))
        {
            return _assertDurableCommit;
        }

        // The provider package is not referenced: plain ADO.NET.
        DbConnection connection = context.Database.GetDbConnection();
        using DbCommand command = connection.CreateCommand();

        // This command is raw ADO.NET, so Database.SetCommandTimeout does not reach it: without this line SQLite's own 30 second
        // default would apply. The one command object carries all three reads. A timeout here stored nothing, so it is FAILED.
        command.CommandTimeout = _commandTimeoutSeconds;
        command.CommandText = "PRAGMA synchronous";
        object? level = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (level is not (2L or 3L))
        {
            return false; // OFF (0) and NORMAL (1) can lose a committed transaction on power loss
        }

        // The journal mode is the second condition. synchronous=FULL protects nothing if the rollback journal is kept in memory or
        // switched off: a crash during a commit can corrupt the database. Only the modes that keep a recoverable journal count.
        command.CommandText = "PRAGMA journal_mode";
        object? mode = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (!IsCrashSafeJournalMode(mode))
        {
            return false;
        }

        // In delete mode the commit is the removal of the journal, and only EXTRA syncs the directory after it: with FULL a power
        // loss just after the commit can bring the journal back, and the next opening rolls the transaction back. SQLite's Windows file
        // layer syncs no directory at any level, so the rule adds nothing there.
        if (level is not 3L && "delete".Equals(mode as string, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // The third condition: the row goes to the main database, whose settings those are, and main is a file. EF Core's INSERT names
        // the table without a schema, and SQLite looks such a name up in temp, then main, then each attached database.
        DbParameter table = command.CreateParameter();
        table.ParameterName = "$table";
        table.Value = context.Model.FindEntityType(typeof(Web3AuditRecord))?.GetTableName() ?? string.Empty;
        command.Parameters.Add(table);
        command.CommandText = SqliteMainFileSql;
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is string { Length: > 0 }; // an in-memory database has no file
    }

    // The main database's file, and no row unless the INSERT of $table goes there: main has a table or view of that name and temp,
    // which is searched first, has none. SQLite's own lookup in one schema, so names compare as they do in the INSERT.
    internal const string SqliteMainFileSql =
        "SELECT file FROM pragma_database_list WHERE name = 'main' "
        + "AND EXISTS (SELECT 1 FROM pragma_table_info($table, 'main')) AND NOT EXISTS (SELECT 1 FROM pragma_table_info($table, 'temp'))";

    // SQLite reports the mode in lower case. MEMORY, OFF and anything unrecognised (including no value) are not crash safe.
    internal static bool IsCrashSafeJournalMode(object? mode) =>
        mode is string name
        && (name.Equals("delete", StringComparison.OrdinalIgnoreCase)
            || name.Equals("truncate", StringComparison.OrdinalIgnoreCase)
            || name.Equals("persist", StringComparison.OrdinalIgnoreCase)
            || name.Equals("wal", StringComparison.OrdinalIgnoreCase));

    // The failure happened before the save began: nothing was stored. A cancelled caller is not a fault and is not logged.
    private AuditReceipt NothingStored(Web3AuditEvent entry, Exception error, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            return Receipt(AuditReceiptStatus.Failed, AuditReceiptReason.Cancelled, entry);
        }

        _log?.NoteUnavailable(error);
        return Receipt(AuditReceiptStatus.Failed, AuditReceiptReason.StorageUnavailable, entry);
    }

    private AuditReceipt Receipt(AuditReceiptStatus status, AuditReceiptReason reason, Web3AuditEvent entry) =>
        AuditReceipt.ForValidated(status, reason, WriterId, entry);

    // The receipt is already decided. A failure to close or dispose must not change it or escape.
    private static async ValueTask CloseConnectionQuietlyAsync(TContext context)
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

    private static async ValueTask DisposeQuietlyAsync(TContext context)
    {
        try
        {
            await context.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Deliberately ignored: see above.
        }
    }

    // True when the write may proceed: at most _maxInFlight writes (the running ones plus the waiting ones) are inside at once.
    private bool TryAdmit()
    {
        int current = Volatile.Read(ref _inFlight);
        while (current < _maxInFlight)
        {
            int seen = Interlocked.CompareExchange(ref _inFlight, current + 1, current);
            if (seen == current)
            {
                return true;
            }

            current = seen;
        }

        return false;
    }

    // A save that threw, for the resolution read and the log. One that returned and wrote nothing has no error: the row alone.
    private sealed record FailedSave(Web3AuditRecord Row, Exception Error);

    // EF Core truncates a TimeSpan to whole seconds, so 200 ms would become 0, which providers read as "no timeout" or "do not wait".
    // The writer rounds up before it calls SetCommandTimeout, which keeps every positive timeout positive.
    private static int WholeSeconds(TimeSpan timeout) => (int)Math.Ceiling(timeout.TotalSeconds);

    // A timer cannot take more than int.MaxValue milliseconds.
    private static void CheckTimeout(TimeSpan value, string name)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero, name);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(value, TimeSpan.FromMilliseconds(int.MaxValue), name);
    }
}
