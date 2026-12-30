using System.Buffers;
using System.Collections.Immutable;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Unicode;
using System.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Logging;

// Every catch (Exception) below turns a failure into a status that names no value, or ignores a failure to clean up after the result
// is decided. A provider's message can quote stored text, so none is passed on.
#pragma warning disable CA1031

namespace EccentricWare.Web3.Auditing.EntityFrameworkCore;

/// <summary>
/// Reads the audit table of one scope at a time: one event by its ID, an operation's events by item, or a scope's events by time.
/// Each query returns either rows without the canonical record (an <see cref="AuditRowPage"/>, which must be disposed) or validated
/// events (an <see cref="AuditEventPage"/>). Both providers, SQLite and PostgreSQL, are told apart by name; any other is refused.
/// </summary>
/// <remarks>
/// <para>
/// <b>The scope is an authorisation decision of the host.</b> The reader authorises no one: derive <c>scope</c> from the
/// authenticated principal, never from request input. A read returns rows of that scope only, compared byte for byte in the process
/// whatever the database's collation equates. An absent event and an event of another scope look the same.
/// </para>
/// <para>
/// <b>A read is not a receipt.</b> It shows what its statement saw, proves neither durability nor order, and each page is its own
/// statement, so a walk is not a snapshot. A row committed during a walk appears only if it sorts after the cursor, and
/// <c>observed_at_ms</c> is the host's own statement, so a walk is not a way to follow new rows.
/// </para>
/// <para>
/// <b>Errors.</b> A caller's mistake throws before a context exists; a failure at run time is an <see cref="AuditReadStatus"/> on the
/// page the call returns, not an exception from the call. <b>Check the page's status first:</b> the members of a refused page that
/// describe results throw <see cref="InvalidOperationException"/>. No exception message or status carries a scope, identifier, cursor, SQL text, stored value or provider message.
/// Misconfiguration throws <see cref="InvalidOperationException"/>: an ambient transaction synchronously; through the returned task,
/// a context that already has a transaction, another provider, a model without <see cref="Web3AuditRecord"/>, or one that gives it a
/// query filter or a value converter, also one declared by the provider type alone, or added for a column type, on a column the reader
/// takes. A compiled model generated without the Native AOT option stores no type mapping, so a conversion added for a column type is
/// not refused with one under Native AOT, where the model is accepted, and can make every read of a trimmed application
/// <see cref="AuditReadStatus.StorageUnavailable"/>. An <see cref="InvalidOperationException"/> from the host's <c>OnConfiguring</c> or <c>OnModelCreating</c>, which run at the
/// read's first use of the context, throws too, and so does a <see cref="MissingMemberException"/> from that first use (a trimmed
/// application with no compiled model can raise one); any other
/// exception there is taken for a failure and is a status.
/// </para>
/// <para>
/// The reader keeps no database state between reads: each takes a clean context from the factory and closes it. Every read is the
/// reader's own command on the context's connection, so EF Core's command interceptors, command logging and execution strategy
/// retries do not apply to it. It starts no thread and calls no <c>Task.Run</c>; SQLite runs these calls synchronously, so a read
/// there blocks its thread.
/// </para>
/// <para>
/// <b>Diagnostics.</b> With <see cref="EfAuditReaderOptions.Logger"/> set, it logs a warning for a refused read (any status but
/// success and the caller's cancellation), for an integrity violation and for a read over one second: at once, then at most once
/// a minute for each. The logger runs on the calling thread, after the read has given back its admission place and its connection,
/// so a stuck one holds up its own caller, with the page it is about to receive, and no other read. A failing logger changes no
/// outcome. No entry holds anything of a request, a row or an exception message. Only a read that starts while warnings are enabled
/// is timed and logged. Integrity violations are also counted, with or without a logger (<see cref="IntegrityViolations"/>).
/// </para>
/// </remarks>
/// <typeparam name="TContext">The host's context type. Its model must include <see cref="Web3AuditRecord"/>.</typeparam>
#pragma warning disable CA1001 // As the writer: the SemaphoreSlim never creates a wait handle, so it owns no unmanaged resource.
public sealed class EfAuditReader<
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.NonPublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)] TContext>
#pragma warning restore CA1001
    where TContext : DbContext
{
    private readonly IDbContextFactory<TContext> _factory;
    private readonly SemaphoreSlim _running;
    private readonly TimeSpan _readTimeout;
    private readonly int _commandTimeoutSeconds;

    // One entry per model the factory's contexts have had; an entry goes when its model does.
    private readonly ConditionalWeakTable<IModel, AuditReadPlan> _plans = [];

    // Null without a logger.
    private readonly EfReaderLog? _log;

    // The provider of the last context a read looked at, a constant, kept only for the log.
    private string? _provider;

    // The running reads and the waiting ones.
    private AdmissionGate _admission;
    private long _integrityViolations;

    /// <summary>Creates a reader. The options are validated and copied.</summary>
    /// <param name="contextFactory">Creates a clean context for each read, on its own connection. A pooled factory, separate from the writer's, is recommended.</param>
    /// <param name="options">The admission limits and the timeout.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A setting of <paramref name="options"/> is outside its documented bounds.</exception>
    [RequiresUnreferencedCode("EF Core is not trim safe. A Native AOT host needs a compiled model.")]
    [RequiresDynamicCode("EF Core is not Native AOT safe. A Native AOT host needs a compiled model.")]
    public EfAuditReader(IDbContextFactory<TContext> contextFactory, EfAuditReaderOptions options)
    {
        ArgumentNullException.ThrowIfNull(contextFactory);
        ArgumentNullException.ThrowIfNull(options);

        // Read each option once: the values are validated and used from these locals.
        int concurrent = options.MaxConcurrentReads;
        int waiting = options.MaxWaitingReads;
        TimeSpan timeout = options.ReadTimeout;
        ILogger? logger = options.Logger;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(concurrent, nameof(options.MaxConcurrentReads));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(concurrent, EfAuditReaderOptions.LargestMaxConcurrentReads, nameof(options.MaxConcurrentReads));
        ArgumentOutOfRangeException.ThrowIfNegative(waiting, nameof(options.MaxWaitingReads));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(waiting, EfAuditReaderOptions.LargestMaxWaitingReads, nameof(options.MaxWaitingReads));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero, nameof(options.ReadTimeout));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(timeout, TimeSpan.FromSeconds(EfAuditReaderOptions.LargestTimeoutSeconds), nameof(options.ReadTimeout));

        _factory = contextFactory;
        _admission = new AdmissionGate(concurrent + waiting);
        _running = new SemaphoreSlim(concurrent, concurrent);
        _readTimeout = timeout;

        // Rounded up, as the writer does: a command timeout of 0 would mean none.
        _commandTimeoutSeconds = (int)Math.Ceiling(timeout.TotalSeconds);
        _log = logger is null ? null : new EfReaderLog(logger, options.TimeProvider);
    }

    /// <summary>
    /// The reads that met a row the database returned and that does not match the request exactly, since this reader was created.
    /// None of them returns a row or an event. The status is <see cref="AuditReadStatus.IntegrityViolation"/>, unless disposing the
    /// database reader or command then fails too: it is then <see cref="AuditReadStatus.StorageUnavailable"/>,
    /// <see cref="AuditReadStatus.Timeout"/> or <see cref="AuditReadStatus.Cancelled"/>, and the read is counted all the same. The
    /// row read past a full page, to tell whether there is more, is not checked; the next page meets it. A value above zero means
    /// that a column's collation equates strings that differ, or that something changed a stored row: look into it. It is counted
    /// with or without <see cref="EfAuditReaderOptions.Logger"/>, every time and not once a minute as the warning is. No other
    /// refusal is counted. The count belongs to this instance, only grows, and may be read from any thread.
    /// </summary>
    public long IntegrityViolations => Interlocked.Read(ref _integrityViolations);

    // For tests: the reads admitted and not finished.
    internal int InFlightReads => _admission.Inside;

    /// <summary>Reads one event as a row, by scope and event ID.</summary>
    /// <param name="scope">The trusted scope. It must satisfy the identifier rule of <see cref="Web3AuditEvent"/>.</param>
    /// <param name="eventId">The event ID.</param>
    /// <param name="cancellationToken">Ends the read with <see cref="AuditReadStatus.Cancelled"/>.</param>
    /// <returns>A page with one row, or none when there is no such event in the scope. Dispose it.</returns>
    /// <exception cref="ArgumentNullException">A string is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">A string is not a valid identifier.</exception>
    /// <exception cref="InvalidOperationException">The host is misconfigured: see the type.</exception>
    public ValueTask<AuditRowPage> ReadRowAsync(string scope, string eventId, CancellationToken cancellationToken = default) =>
        ReadRowsAsync(PointRequest(scope, eventId), cancellationToken);

    /// <summary>Reads one validated event by scope and event ID.</summary>
    /// <param name="scope">The trusted scope. It must satisfy the identifier rule of <see cref="Web3AuditEvent"/>.</param>
    /// <param name="eventId">The event ID.</param>
    /// <param name="cancellationToken">Ends the read with <see cref="AuditReadStatus.Cancelled"/>.</param>
    /// <returns>A page with one event, or none when there is no such event in the scope.</returns>
    /// <exception cref="ArgumentNullException">A string is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">A string is not a valid identifier.</exception>
    /// <exception cref="InvalidOperationException">The host is misconfigured: see the type.</exception>
    public ValueTask<AuditEventPage> ReadEventAsync(string scope, string eventId, CancellationToken cancellationToken = default) =>
        ReadEventsAsync(PointRequest(scope, eventId), cancellationToken);

    /// <summary>Reads an operation's events as rows, ordered by item ordinal and then event ID.</summary>
    /// <param name="scope">The trusted scope.</param>
    /// <param name="operationId">The operation.</param>
    /// <param name="pageSize">The most rows to return, 1 to <see cref="EfAuditReaderOptions.LargestPageSize"/>.</param>
    /// <param name="cursor">The <c>NextCursor</c> of the page before, or <see langword="null"/> for the first page. A cursor holds a position only: pass the same operation and range with it.</param>
    /// <param name="minItemOrdinal">The lowest item ordinal to return, at least 0.</param>
    /// <param name="maxItemOrdinal">The highest item ordinal to return, at least <paramref name="minItemOrdinal"/>.</param>
    /// <param name="cancellationToken">Ends the read with <see cref="AuditReadStatus.Cancelled"/>.</param>
    /// <returns>A page of rows. Dispose it.</returns>
    /// <exception cref="ArgumentNullException">A string other than <paramref name="cursor"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">A string is not a valid identifier.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A number is outside its bounds.</exception>
    /// <exception cref="InvalidOperationException">The host is misconfigured: see the type.</exception>
    public ValueTask<AuditRowPage> ReadRowsByOperationAsync(
        string scope,
        string operationId,
        int pageSize = EfAuditReaderOptions.DefaultPageSize,
        string? cursor = null,
        int minItemOrdinal = 0,
        int maxItemOrdinal = int.MaxValue,
        CancellationToken cancellationToken = default) =>
        ReadRowsAsync(OperationRequest(scope, operationId, minItemOrdinal, maxItemOrdinal, pageSize, EfAuditReaderOptions.LargestPageSize, cursor), cancellationToken);

    /// <summary>Reads an operation's events, validated, ordered by item ordinal and then event ID.</summary>
    /// <param name="scope">The trusted scope.</param>
    /// <param name="operationId">The operation.</param>
    /// <param name="pageSize">The most events to return, 1 to <see cref="EfAuditReaderOptions.LargestEventPageSize"/>.</param>
    /// <param name="cursor">The <c>NextCursor</c> of the page before, or <see langword="null"/> for the first page.</param>
    /// <param name="minItemOrdinal">The lowest item ordinal to return, at least 0.</param>
    /// <param name="maxItemOrdinal">The highest item ordinal to return, at least <paramref name="minItemOrdinal"/>.</param>
    /// <param name="cancellationToken">Ends the read with <see cref="AuditReadStatus.Cancelled"/>.</param>
    /// <returns>A page of events.</returns>
    /// <exception cref="ArgumentNullException">A string other than <paramref name="cursor"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">A string is not a valid identifier.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A number is outside its bounds.</exception>
    /// <exception cref="InvalidOperationException">The host is misconfigured: see the type.</exception>
    public ValueTask<AuditEventPage> ReadEventsByOperationAsync(
        string scope,
        string operationId,
        int pageSize = EfAuditReaderOptions.DefaultEventPageSize,
        string? cursor = null,
        int minItemOrdinal = 0,
        int maxItemOrdinal = int.MaxValue,
        CancellationToken cancellationToken = default) =>
        ReadEventsAsync(OperationRequest(scope, operationId, minItemOrdinal, maxItemOrdinal, pageSize, EfAuditReaderOptions.LargestEventPageSize, cursor), cancellationToken);

    /// <summary>Reads a scope's events in a time range as rows, ordered by observation time and then event ID.</summary>
    /// <param name="scope">The trusted scope.</param>
    /// <param name="from">The start of the range, included.</param>
    /// <param name="to">The end of the range, excluded: after <paramref name="from"/> and at most <see cref="EfAuditReaderOptions.LargestTimeRangeDays"/> days after it.</param>
    /// <param name="pageSize">The most rows to return, 1 to <see cref="EfAuditReaderOptions.LargestPageSize"/>.</param>
    /// <param name="cursor">The <c>NextCursor</c> of the page before, or <see langword="null"/> for the first page. A cursor holds a position only: pass the same range with it.</param>
    /// <param name="cancellationToken">Ends the read with <see cref="AuditReadStatus.Cancelled"/>.</param>
    /// <returns>A page of rows. Dispose it.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="scope"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="scope"/> is not a valid identifier.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The range or the page size is outside its bounds.</exception>
    /// <exception cref="InvalidOperationException">The host is misconfigured: see the type.</exception>
    public ValueTask<AuditRowPage> ReadRowsByTimeAsync(
        string scope,
        DateTimeOffset from,
        DateTimeOffset to,
        int pageSize = EfAuditReaderOptions.DefaultPageSize,
        string? cursor = null,
        CancellationToken cancellationToken = default) =>
        ReadRowsAsync(TimeRequest(scope, from, to, pageSize, EfAuditReaderOptions.LargestPageSize, cursor), cancellationToken);

    /// <summary>Reads a scope's events in a time range, validated, ordered by observation time and then event ID.</summary>
    /// <param name="scope">The trusted scope.</param>
    /// <param name="from">The start of the range, included.</param>
    /// <param name="to">The end of the range, excluded: after <paramref name="from"/> and at most <see cref="EfAuditReaderOptions.LargestTimeRangeDays"/> days after it.</param>
    /// <param name="pageSize">The most events to return, 1 to <see cref="EfAuditReaderOptions.LargestEventPageSize"/>.</param>
    /// <param name="cursor">The <c>NextCursor</c> of the page before, or <see langword="null"/> for the first page.</param>
    /// <param name="cancellationToken">Ends the read with <see cref="AuditReadStatus.Cancelled"/>.</param>
    /// <returns>A page of events.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="scope"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="scope"/> is not a valid identifier.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The range or the page size is outside its bounds.</exception>
    /// <exception cref="InvalidOperationException">The host is misconfigured: see the type.</exception>
    public ValueTask<AuditEventPage> ReadEventsByTimeAsync(
        string scope,
        DateTimeOffset from,
        DateTimeOffset to,
        int pageSize = EfAuditReaderOptions.DefaultEventPageSize,
        string? cursor = null,
        CancellationToken cancellationToken = default) =>
        ReadEventsAsync(TimeRequest(scope, from, to, pageSize, EfAuditReaderOptions.LargestEventPageSize, cursor), cancellationToken);

    // Past the argument checks. A test calls it with values the public methods refuse, to show that they stay parameters.
    internal ValueTask<AuditRowPage> ReadRowsAsync(Request request, CancellationToken cancellationToken) =>
        ExecuteAsync(
            request,
            static (reader, context, plan, request, token) => reader.FillRowsAsync(context, plan, request, token),
            cancellationToken);

    private ValueTask<AuditEventPage> ReadEventsAsync(Request request, CancellationToken cancellationToken) =>
        ExecuteAsync(
            request,
            static (reader, context, plan, request, token) => reader.FillEventsAsync(context, plan, request, token),
            cancellationToken);

    // ---- arguments ----

    private static Request PointRequest(string scope, string eventId)
    {
        AuditFieldRules.RequiredIdentifier(scope, nameof(scope));
        AuditFieldRules.RequiredIdentifier(eventId, nameof(eventId));
        RefuseAmbientTransaction();
        return new Request(AuditQueryShape.Point, new AuditReadFilter(scope) { EventId = eventId }, PageSize: 1);
    }

    private static Request OperationRequest(string scope, string operationId, int minItemOrdinal, int maxItemOrdinal, int pageSize, int largestPageSize, string? cursor)
    {
        AuditFieldRules.RequiredIdentifier(scope, nameof(scope));
        AuditFieldRules.RequiredIdentifier(operationId, nameof(operationId));
        ArgumentOutOfRangeException.ThrowIfNegative(minItemOrdinal);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxItemOrdinal, minItemOrdinal);
        CheckPageSize(pageSize, largestPageSize);
        RefuseAmbientTransaction();
        Request request = new(
            AuditQueryShape.OperationFirst,
            new AuditReadFilter(scope) { OperationId = operationId, MinItemOrdinal = minItemOrdinal, MaxItemOrdinal = maxItemOrdinal },
            pageSize);
        if (cursor is null)
        {
            return request;
        }

        if (!AuditReadCursor.TryRead(cursor, AuditReadOrder.Operation, out long position, out string eventId))
        {
            return request with { InvalidCursor = true };
        }

        // A position before the range starts at the range: the continuation text has no lower bound of its own.
        return position < minItemOrdinal ? request : request with { Shape = AuditQueryShape.OperationAfter, Position = position, AfterEventId = eventId };
    }

    private static Request TimeRequest(string scope, DateTimeOffset from, DateTimeOffset to, int pageSize, int largestPageSize, string? cursor)
    {
        AuditFieldRules.RequiredIdentifier(scope, nameof(scope));
        if (to <= from || to - from > TimeSpan.FromDays(EfAuditReaderOptions.LargestTimeRangeDays))
        {
            throw new ArgumentOutOfRangeException(nameof(to), "The range must end after it starts and be at most LargestTimeRangeDays days long.");
        }

        CheckPageSize(pageSize, largestPageSize);
        RefuseAmbientTransaction();
        Request request = new(
            AuditQueryShape.TimeFirst,
            new AuditReadFilter(scope) { FirstMillisecond = CeilingMilliseconds(from), LastMillisecond = CeilingMilliseconds(to) - 1 },
            pageSize);
        if (cursor is null)
        {
            return request;
        }

        return AuditReadCursor.TryRead(cursor, AuditReadOrder.Time, out long position, out string eventId)
            ? request with { Shape = AuditQueryShape.TimeAfter, Position = position, AfterEventId = eventId }
            : request with { InvalidCursor = true };
    }

    private static void CheckPageSize(int pageSize, int largest)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pageSize, largest);
    }

    private static void RefuseAmbientTransaction()
    {
        if (Transaction.Current is not null)
        {
            throw new InvalidOperationException("An ambient System.Transactions transaction is active. An audit read must not join it. Read outside the TransactionScope.");
        }
    }

    // The first stored millisecond at or after a time. Stored times are whole milliseconds, so both bounds round up.
    private static long CeilingMilliseconds(DateTimeOffset time) =>
        time.ToUnixTimeMilliseconds() + (time.UtcTicks % TimeSpan.TicksPerMillisecond == 0 ? 0 : 1);

    // ---- admission, timeout, context ----

    // One method for the whole of a call, so that a read pays for one state machine around its query, logged or not.
    private async ValueTask<TResult> ExecuteAsync<TResult>(
        Request request,
        Func<EfAuditReader<TContext>, TContext, AuditReadPlan, Request, CancellationToken, ValueTask<TResult>> read,
        CancellationToken cancellationToken)
        where TResult : IAuditReadOutcome
    {
        // Null unless a logger wants warnings as the read starts. It is declared first, so it is disposed, and the read logged, after
        // the blocks below have given back the connection and the slot: nothing is logged while the read holds either.
        using EfReaderLog.LoggedRead? logged = _log?.Begin(request.QueryName);
        if (cancellationToken.IsCancellationRequested)
        {
            return Ending(logged, Refused<TResult>(AuditReadStatus.Cancelled));
        }

        if (request.InvalidCursor)
        {
            return Ending(logged, Refused<TResult>(AuditReadStatus.InvalidCursor));
        }

        // Admission costs one compare-and-swap: a refused read creates no context and touches no database.
        if (!_admission.TryEnter())
        {
            return Ending(logged, Refused<TResult>(AuditReadStatus.Saturated));
        }

        try
        {
            using CancellationTokenSource timeout = new(_readTimeout);
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            try
            {
                await _running.WaitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return Ending(logged, Refused<TResult>(cancellationToken.IsCancellationRequested ? AuditReadStatus.Cancelled : AuditReadStatus.Timeout));
            }

            try
            {
                TContext context;
                try
                {
                    context = await _factory.CreateDbContextAsync(linked.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    return Ending(logged, Refused<TResult>(Failure(cancellationToken, timeout.Token)), ex);
                }

                try
                {
                    // The first use of the context, where EF Core runs the host's OnConfiguring and OnModelCreating. A misconfiguration
                    // is not a storage failure and throws, as InvalidOperationException or, from trimming, MissingMemberException;
                    // anything else is a failed read.
                    AuditReadPlan plan;
                    try
                    {
                        if (context.Database.CurrentTransaction is not null)
                        {
                            throw new InvalidOperationException("The context from the factory already has a transaction. An audit read needs a clean context outside any business transaction.");
                        }

                        plan = PlanFor(context);
                    }
                    catch (Exception ex) when (ex is not (InvalidOperationException or MissingMemberException))
                    {
                        return Ending(logged, Refused<TResult>(Failure(cancellationToken, timeout.Token)), ex);
                    }

                    try
                    {
                        await context.Database.OpenConnectionAsync(linked.Token).ConfigureAwait(false);

                        // Awaited first: a call with the await among its arguments makes every read hold the others across it.
                        TResult page = await read(this, context, plan, request, linked.Token).ConfigureAwait(false);
                        return Ending(logged, page);
                    }
                    catch (Exception ex)
                    {
                        return Ending(logged, Refused<TResult>(Failure(cancellationToken, timeout.Token)), ex);
                    }
                }
                finally
                {
                    // Closing matches the opening above.
                    await AuditContextRelease.ReleaseQuietlyAsync(context, closeConnection: true).ConfigureAwait(false);
                }
            }
            finally
            {
                _running.Release();
            }
        }
        finally
        {
            _admission.Leave();
        }
    }

    // What the read returns, after saying to its log, if it has one, how it ended. A read that throws says nothing and is not logged.
    private TResult Ending<TResult>(EfReaderLog.LoggedRead? logged, TResult page, Exception? error = null)
        where TResult : IAuditReadOutcome
    {
        logged?.Ends(page.Status, error, _provider);
        return page;
    }

    // The refused page of whichever kind the read returns. A factory passed down for it would be one more thing every read holds.
    private static TResult Refused<TResult>(AuditReadStatus status) =>
        (TResult)(typeof(TResult) == typeof(AuditRowPage) ? (object)AuditRowPage.Refused(status) : AuditEventPage.Refused(status));

    // Why a call that threw ended. A damaged stored value is reported where it is read, not from here: an exception of the same
    // type from the factory or the connection says nothing about a row.
    private static AuditReadStatus Failure(CancellationToken caller, CancellationToken timeout)
    {
        if (caller.IsCancellationRequested)
        {
            return AuditReadStatus.Cancelled;
        }

        return timeout.IsCancellationRequested ? AuditReadStatus.Timeout : AuditReadStatus.StorageUnavailable;
    }

    // The provider is checked once for each model, which belongs to one provider: EF Core builds its name anew at every reading of
    // it, at a cost of nearly 1 KiB.
    private AuditReadPlan PlanFor(TContext context)
    {
        if (!_plans.TryGetValue(context.Model, out AuditReadPlan? plan))
        {
            plan = AuditReadPlan.Create(context);
            _plans.AddOrUpdate(context.Model, plan);
        }

        if (_log is not null)
        {
            _provider = plan.Postgres ? AuditReadPlan.PostgresProvider : AuditReadPlan.SqliteProvider;
        }

        return plan;
    }

    // ---- the queries ----

    private async ValueTask<AuditRowPage> FillRowsAsync(TContext context, AuditReadPlan plan, Request request, CancellationToken token)
    {
        // The page is the host's only once it is returned. Until then it is disposed here, also when the reader or the command fails
        // as it is disposed, after the page was filled.
        AuditRowPage? page = null;
        bool returned = false;
        try
        {
            {
                using DbCommand command = CreateCommand(context, plan, request, withRecord: false);
                DbDataReader rows = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, token).ConfigureAwait(false);
                await using ConfiguredAsyncDisposable disposal = rows.ConfigureAwait(false);
                page = new(request.Filter, request.PageSize, plan.Postgres);
                while (await rows.ReadAsync(token).ConfigureAwait(false))
                {
                    // One row more than the page is asked for: it only says that there is more.
                    if (page.Count == request.PageSize)
                    {
                        if (request.Order is { } order && !page.TrySetNextCursor(order))
                        {
                            return AuditRowPage.Refused(AuditReadStatus.CorruptRecord);
                        }

                        break;
                    }

                    AuditReadStatus status = page.Add(rows);
                    if (status != AuditReadStatus.Success)
                    {
                        return AuditRowPage.Refused(Note(status));
                    }
                }
            }

            returned = true;
            return page;
        }
        finally
        {
            if (!returned)
            {
                page?.Dispose();
            }
        }
    }

    private async ValueTask<AuditEventPage> FillEventsAsync(TContext context, AuditReadPlan plan, Request request, CancellationToken token)
    {
        using DbCommand command = CreateCommand(context, plan, request, withRecord: true);
        DbDataReader rows = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, token).ConfigureAwait(false);
        await using ConfiguredAsyncDisposable disposal = rows.ConfigureAwait(false);

        // One row at a time is decoded and checked as a row, and then compared with the event its record holds.
        using AuditRowPage row = new(request.Filter, 1, plan.Postgres);
        ImmutableArray<Web3AuditEvent>.Builder events = ImmutableArray.CreateBuilder<Web3AuditEvent>(request.PageSize);
        string? cursor = null;
        byte[] record = ArrayPool<byte>.Shared.Rent(AuditCanonicalParser.MaxRecordBytes + 1);
        try
        {
            while (await rows.ReadAsync(token).ConfigureAwait(false))
            {
                if (events.Count == request.PageSize)
                {
                    Web3AuditEvent last = events[^1];
                    if (request.Order is { } order)
                    {
                        cursor = AuditReadCursor.TryWrite(order, order == AuditReadOrder.Time ? last.ObservedAtUnixMilliseconds : last.ItemOrdinal, last.EventId);
                    }

                    break;
                }

                row.Clear();
                AuditReadStatus status = row.Add(rows);
                if (status != AuditReadStatus.Success)
                {
                    return AuditEventPage.Refused(Note(status));
                }

                int column = rows.FieldCount - 1;
                if (rows.IsDBNull(column) || rows.GetFieldType(column) != typeof(string))
                {
                    return AuditEventPage.Refused(AuditReadStatus.CorruptRecord);
                }

                int length = plan.Postgres
                    ? (int)rows.GetBytes(column, 0, record, 0, AuditCanonicalParser.MaxRecordBytes + 1)
                    : CopyRecord(rows.GetString(column), record);
                if (AuditCanonicalParser.Parse(record.AsSpan(0, length), out Web3AuditEvent? entry) != AuditRecordParseResult.Parsed
                    || !row.Matches(0, entry!))
                {
                    return AuditEventPage.Refused(AuditReadStatus.CorruptRecord);
                }

                events.Add(entry!);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(record, clearArray: true);
        }

        return new AuditEventPage(AuditReadStatus.Success, events.DrainToImmutable(), cursor);
    }

    // As much of the record's UTF-8 as the buffer takes. A longer one then fails as the parser says it does.
    private static int CopyRecord(string record, byte[] buffer)
    {
        _ = Utf8.FromUtf16(record, buffer.AsSpan(0, AuditCanonicalParser.MaxRecordBytes + 1), out _, out int written);
        return written;
    }

    private DbCommand CreateCommand(TContext context, AuditReadPlan plan, in Request request, bool withRecord)
    {
        DbCommand command = context.Database.GetDbConnection().CreateCommand();
        AuditStatement statement = plan.Statement(request.Shape, withRecord);
        command.CommandText = statement.Text;
        command.CommandTimeout = _commandTimeoutSeconds;
        foreach (string name in statement.Parameters)
        {
            DbParameter parameter = command.CreateParameter();
            if (!plan.Postgres)
            {
                parameter.ParameterName = name;
            }

            parameter.Value = Value(name, request);
            command.Parameters.Add(parameter);
        }

        return command;
    }

    // The value a parameter of a statement stands for in this request.
    private static object Value(string parameter, in Request request)
    {
        AuditReadFilter filter = request.Filter;
        return parameter switch
        {
            "@scope" => filter.Scope,
            "@event" => filter.EventId!,
            "@operation" => filter.OperationId!,
            "@min" => (int)filter.MinItemOrdinal,
            "@max" => (int)filter.MaxItemOrdinal,
            "@from" => request.Shape == AuditQueryShape.TimeAfter ? Math.Max(filter.FirstMillisecond, request.Position) : filter.FirstMillisecond,
            "@to" => filter.LastMillisecond + 1,
            "@after" => request.Shape == AuditQueryShape.OperationAfter ? (object)(int)request.Position : request.Position,
            "@afterId" => request.AfterEventId!,
            _ => request.PageSize + 1,
        };
    }

    private AuditReadStatus Note(AuditReadStatus status)
    {
        if (status == AuditReadStatus.IntegrityViolation)
        {
            Interlocked.Increment(ref _integrityViolations);
        }

        return status;
    }

    // One validated read: its shape, the filters each row must match, the page size and the cursor's position.
    internal readonly record struct Request(AuditQueryShape Shape, AuditReadFilter Filter, int PageSize)
    {
        internal long Position { get; init; }

        internal string? AfterEventId { get; init; }

        internal bool InvalidCursor { get; init; }

        // The kind of query, as the log names it.
        internal string QueryName => Shape switch
        {
            AuditQueryShape.OperationFirst or AuditQueryShape.OperationAfter => "Operation",
            AuditQueryShape.TimeFirst or AuditQueryShape.TimeAfter => "Time",
            _ => "Point",
        };

        // Null for the point lookup, which has no next page.
        internal AuditReadOrder? Order => Shape switch
        {
            AuditQueryShape.OperationFirst or AuditQueryShape.OperationAfter => AuditReadOrder.Operation,
            AuditQueryShape.TimeFirst or AuditQueryShape.TimeAfter => AuditReadOrder.Time,
            _ => null,
        };
    }
}
