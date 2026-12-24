using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Transactions;
using Microsoft.EntityFrameworkCore;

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
/// the writer has verified it. For SQLite it reads <c>PRAGMA synchronous</c> on the connection it saves with (2 FULL or 3 EXTRA) and
/// checks that the main database is a file (<c>PRAGMA database_list</c>; an in-memory database is never durable). For another provider
/// it returns COMMITTED only when <see cref="EfAuditWriterOptions.AssertDurableCommit"/> is set. Otherwise it returns
/// <see cref="AuditReceiptStatus.Accepted"/>.
/// </para>
/// <para>
/// <b>Uncertain saves are resolved once.</b> Any exception from the save (a primary key violation, a timeout, a lost connection,
/// cancellation after the save began) is followed by one read of the row on a fresh context, bounded by
/// <see cref="EfAuditWriterOptions.ResolutionTimeout"/> and never by the caller's token. A stored record equal to this event's canonical
/// record is <see cref="AuditReceiptReason.DuplicateRetry"/> (COMMITTED or ACCEPTED as above); a different stored record is
/// <see cref="AuditReceiptStatus.Failed"/> with <see cref="AuditReceiptReason.Conflict"/>; no row, or a read that fails, is
/// <see cref="AuditReceiptStatus.Unknown"/>. An absent row is never FAILED, because the failed save may have committed. Records are
/// compared, never fingerprints alone.
/// </para>
/// <para>
/// <b>Nothing stored.</b> A failure before the save began (the factory, the connection, the durability check) is FAILED with
/// <see cref="AuditReceiptReason.StorageUnavailable"/>; a cancelled token before the save began is FAILED with
/// <see cref="AuditReceiptReason.Cancelled"/>; a write beyond the admission limit is FAILED with
/// <see cref="AuditReceiptReason.Saturated"/>, without touching the database.
/// </para>
/// <para>
/// <b>Misconfiguration throws.</b> An ambient <see cref="Transaction.Current"/>, a context from the factory that already has a
/// transaction, and a context whose model lacks <see cref="Web3AuditRecord"/> throw <see cref="InvalidOperationException"/>, before
/// anything is stored. The writer never creates the schema, migrates or defines a context, and never calls <c>Task.Run</c>.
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

    private int _inFlight;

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
    }

    /// <summary>
    /// The identity stamped on every receipt this writer issues. It also implements <see cref="IAuditWriter.WriterId"/>, so a host
    /// that holds the writer as an <see cref="IAuditWriter"/> reads the same value.
    /// </summary>
    public string WriterId { get; }

    /// <summary>
    /// Always <see cref="AuditWriterDurability.Durable"/>: a capability, not a promise about one write. The writer cannot know its
    /// provider without creating a context, so it reports the level it can reach and returns COMMITTED only for a write whose
    /// durability it established. A host gates each action on <see cref="AuditReceipt.IsCommittedFor"/>. This implements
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
    /// An ambient <see cref="Transaction.Current"/> exists, the factory returned a context that already has a transaction, or the
    /// context's model lacks <see cref="Web3AuditRecord"/>. Nothing was stored.
    /// </exception>
    public Task<AuditReceipt> WriteAsync(Web3AuditEvent entry, CancellationToken cancellationToken)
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

    private async Task<AuditReceipt> WriteCoreAsync(Web3AuditEvent entry, CancellationToken ct)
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
            return Receipt(AuditReceiptStatus.Failed, AuditReceiptReason.Saturated, entry);
        }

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
                return await WriteAdmittedAsync(entry, ct).ConfigureAwait(false);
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
    }

    private async Task<AuditReceipt> WriteAdmittedAsync(Web3AuditEvent entry, CancellationToken ct)
    {
        TContext context;
        try
        {
            context = await _factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return NothingStored(entry, ct);
        }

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

            // Everything up to the save is pre-dispatch: a failure here stored nothing. The row is built once; its record text is
            // what a resolution read compares against.
            Web3AuditRecord row;
            bool durable;
            try
            {
                context.Database.SetCommandTimeout(_commandTimeoutSeconds);
                durable = await IsDurableAsync(context, ct).ConfigureAwait(false);
                row = Web3AuditRecord.From(entry);
                context.Set<Web3AuditRecord>().Add(row);
                ct.ThrowIfCancellationRequested();
            }
            catch (Exception)
            {
                return NothingStored(entry, ct);
            }

            try
            {
                await context.SaveChangesAsync(ct).ConfigureAwait(false);
                return Receipt(durable ? AuditReceiptStatus.Committed : AuditReceiptStatus.Accepted, AuditReceiptReason.Retained, entry);
            }
            catch (Exception)
            {
                // The save began, so the row may or may not be stored. One portable rule resolves every exception.
                return await ResolveAsync(entry, row.Record, durable).ConfigureAwait(false);
            }
        }
        finally
        {
            await DisposeQuietlyAsync(context).ConfigureAwait(false);
        }
    }

    // One read of the stored record for this key, on a fresh context, bounded by its own timeout and not by the caller's token.
    private async Task<AuditReceipt> ResolveAsync(Web3AuditEvent entry, string record, bool durable)
    {
        try
        {
            using CancellationTokenSource timeout = new(_resolutionTimeout);
            TContext read = await _factory.CreateDbContextAsync(timeout.Token).ConfigureAwait(false);
            string? stored;
            try
            {
                read.Database.SetCommandTimeout(_resolutionTimeoutSeconds);
                string scope = entry.Scope;
                string eventId = entry.EventId;
                stored = await read.Set<Web3AuditRecord>()
                    .AsNoTracking()
                    .Where(r => r.Scope == scope && r.EventId == eventId)
                    .Select(r => r.Record)
                    .FirstOrDefaultAsync(timeout.Token)
                    .ConfigureAwait(false);
            }
            finally
            {
                await DisposeQuietlyAsync(read).ConfigureAwait(false);
            }

            if (stored is null)
            {
                return Receipt(AuditReceiptStatus.Unknown, AuditReceiptReason.None, entry);
            }

            return string.Equals(stored, record, StringComparison.Ordinal)
                ? Receipt(durable ? AuditReceiptStatus.Committed : AuditReceiptStatus.Accepted, AuditReceiptReason.DuplicateRetry, entry)
                : Receipt(AuditReceiptStatus.Failed, AuditReceiptReason.Conflict, entry);
        }
        catch (Exception)
        {
            return Receipt(AuditReceiptStatus.Unknown, AuditReceiptReason.None, entry);
        }
    }

    // Whether a successful save is a durable commit. SQLite: verified on the connection the save will use. Another provider: only
    // when the host asserted it.
    private async Task<bool> IsDurableAsync(TContext context, CancellationToken ct)
    {
        if (!string.Equals(context.Database.ProviderName, SqliteProviderName, StringComparison.Ordinal))
        {
            return _assertDurableCommit;
        }

        // Open the connection now so both PRAGMAs and the save run on it. The provider package is not referenced: plain ADO.NET.
        await context.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        DbConnection connection = context.Database.GetDbConnection();
        using DbCommand command = connection.CreateCommand();
        command.CommandText = "PRAGMA synchronous";
        object? level = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (level is not (2L or 3L))
        {
            return false; // OFF (0) and NORMAL (1) can lose a committed transaction on power loss
        }

        command.CommandText = "PRAGMA database_list";
        using DbDataReader reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (string.Equals(reader.GetString(1), "main", StringComparison.Ordinal))
            {
                return !reader.IsDBNull(2) && reader.GetString(2).Length > 0; // an in-memory database has no file
            }
        }

        return false;
    }

    // The failure happened before the save began: nothing was stored.
    private AuditReceipt NothingStored(Web3AuditEvent entry, CancellationToken ct) =>
        Receipt(AuditReceiptStatus.Failed, ct.IsCancellationRequested ? AuditReceiptReason.Cancelled : AuditReceiptReason.StorageUnavailable, entry);

    private AuditReceipt Receipt(AuditReceiptStatus status, AuditReceiptReason reason, Web3AuditEvent entry) =>
        AuditReceipt.ForValidated(status, reason, WriterId, entry);

    // The receipt is already decided. A failure to dispose a context must not change it or escape.
    private static async Task DisposeQuietlyAsync(TContext context)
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

    // EF Core truncates a TimeSpan to whole seconds, so 200 ms would become 0, which providers read as "no timeout" or "do not wait".
    // Rounding up keeps every positive timeout positive.
    private static int WholeSeconds(TimeSpan timeout) => (int)Math.Ceiling(timeout.TotalSeconds);

    // A timer cannot take more than int.MaxValue milliseconds.
    private static void CheckTimeout(TimeSpan value, string name)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero, name);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(value, TimeSpan.FromMilliseconds(int.MaxValue), name);
    }
}
