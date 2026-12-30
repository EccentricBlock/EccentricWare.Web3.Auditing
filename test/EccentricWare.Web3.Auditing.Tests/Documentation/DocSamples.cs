using System.Data.Common;
using System.Text.Json;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;

namespace EccentricWare.Web3.Auditing.Tests.Documentation;

/// <summary>
/// Every C# block in the documentation is copied from a region here, so it compiles and runs. DocumentationTests fails if a
/// block drifts from its region. A region is <c>#region sample:name</c> to <c>#endregion</c>. Edit the sample here first.
/// </summary>
internal static class DocSamples
{
    #region sample:quick-start
    public static async Task<AuditReceipt> RecordADeniedRequestAsync(string directory)
    {
        // One writer owns the directory for as long as it lives. A host creates it once, shares it and disposes it when it stops:
        // a second writer on the same directory fails with an IOException. This method creates and disposes one only to stay short.
        using JsonlAuditWriter writer = new(new JsonlAuditWriterOptions { DirectoryPath = directory });

        // Build the event once and keep it. To retry, send this same object again: an event rebuilt
        // with a fresh timestamp is different content, and the writer rejects it as a conflict.
        Web3AuditEvent decision = new(
            Web3AuditEventKind.Decision,
            scope: "tenant-a",
            producer: "chaindall.host",
            eventId: "evt-0001",
            operationId: "op-0001",
            itemOrdinal: 0,
            attemptId: "attempt-1",
            observedAt: DateTimeOffset.UtcNow,
            disposition: AuditDisposition.Deny,
            comparison: AuditComparison.Mismatch,
            actionWithheld: true,
            requestReference: "req:0001",
            findingCodes: ["AMOUNT_MISMATCH"]);

        AuditReceipt receipt = await writer.WriteAsync(decision, CancellationToken.None);

        // ACCEPTED with Retained: the line is in the file and handed to the operating system. The JSONL writer never says
        // COMMITTED, so a route that requires durable evidence cannot use it.
        return receipt;
    }
    #endregion

    #region sample:log-mirror
    public static async Task<bool> RecordAndMirrorAsync(
        IAuditWriter authoritative, string authoritativeWriterId, LogMirrorAuditWriter mirror, Web3AuditEvent decision, CancellationToken cancellationToken)
    {
        AuditReceipt receipt = await authoritative.WriteAsync(decision, cancellationToken);

        // A copy for the log. Its receipt is never COMMITTED, and the gate below does not look at it. It is not cancelled with the
        // request, so a decision that was recorded is also mirrored.
        _ = await mirror.WriteAsync(decision, CancellationToken.None);

        return receipt.IsCommittedFor(authoritativeWriterId, decision);
    }

    public static LogMirrorAuditWriter CreateMirror(ILoggerFactory loggerFactory) => new(new LogMirrorAuditWriterOptions
    {
        LoggerFactory = loggerFactory,
        // Outcome is the default and copies no scope or identifier. Keys adds them, and Full adds the whole event.
        Content = LogMirrorContent.Keys,
    });
    #endregion

    #region sample:log-warnings
    public static JsonlAuditWriter CreateWriterThatWarns(string directory, ILoggerFactory loggerFactory) => new(new JsonlAuditWriterOptions
    {
        DirectoryPath = directory,
        Logger = loggerFactory.CreateLogger("EccentricWare.Web3.Auditing"),
    });
    #endregion

    #region sample:verification-event
    public static Web3AuditEvent StandaloneVerification() => new(
        Web3AuditEventKind.Verification,
        scope: "tenant-a",
        producer: "security.engine",
        eventId: "evt-verify-0001",
        operationId: "op-0001",
        itemOrdinal: 0,
        attemptId: "attempt-1",
        observedAt: DateTimeOffset.UtcNow,
        comparison: AuditComparison.Incomplete,
        expectationLink: AuditExpectationLink.SuppliedIncomplete,
        requestReference: "req:0001",
        findingCodes: ["TX-01"],
        gapCodes: ["PRIOR_ALLOWANCE_MISSING"],
        evidenceReferences: ["evidence:capture-17"]);
    #endregion

    #region sample:decision-and-outcome
    public static (Web3AuditEvent Decision, Web3AuditEvent Outcome) PlannedDispatch()
    {
        Web3AuditEvent decision = new(
            Web3AuditEventKind.Decision,
            scope: "tenant-a",
            producer: "chaindall.host",
            eventId: "evt-0002",
            operationId: "op-0002",
            itemOrdinal: 0,
            attemptId: "attempt-1",
            observedAt: DateTimeOffset.UtcNow,
            disposition: AuditDisposition.Allow,
            comparison: AuditComparison.Match,
            expectationLink: AuditExpectationLink.Linked,
            requestReference: "req:0002",
            expectationReference: "order:77",
            policyReference: "policy:pilot-1",
            factsReference: "facts:rev-12");

        // The outcome is its own event, linked to the decision. Never merge the two across a side effect.
        Web3AuditEvent outcome = new(
            Web3AuditEventKind.Outcome,
            scope: "tenant-a",
            producer: "chaindall.host",
            eventId: "evt-0003",
            operationId: "op-0002",
            itemOrdinal: 0,
            attemptId: "attempt-1",
            observedAt: DateTimeOffset.UtcNow,
            parentEventId: decision.EventId,
            observedOutcome: AuditObservedOutcome.Succeeded,
            requestReference: "req:0002");

        return (decision, outcome);
    }
    #endregion

    #region sample:writer-options
    public static MemoryAuditWriter SmallWriterForATest() => new(new MemoryAuditWriterOptions
    {
        MaxEventBytes = 1024,
        MaxEvents = 8,
        MaxTotalBytes = 4096,
        WriterId = "memory:test",
    });
    #endregion

    #region sample:inspect
    public static (ImmutableArray<Web3AuditEvent> Events, MemoryAuditWriterStatistics Statistics) Inspect(MemoryAuditWriter writer)
    {
        // Both are immutable copies. Events are immutable, so keeping the snapshot is safe.
        ImmutableArray<Web3AuditEvent> retained = writer.GetRetainedEvents();
        MemoryAuditWriterStatistics statistics = writer.GetStatistics();

        // Retained and lost evidence always balance.
        long evicted = statistics.AppendedEvents - statistics.RetainedEvents;
        if (evicted != statistics.EvictedEvents)
        {
            throw new InvalidOperationException("The counters do not balance.");
        }

        return (retained, statistics);
    }
    #endregion

    #region sample:encoded-size
    public static int EncodedSizeOf(Web3AuditEvent entry)
    {
        // Canonical UTF-8 bytes of the compact JSON record. One pass, nothing is serialised. Not managed memory.
        return entry.GetCanonicalEncodedSize();
    }
    #endregion

    #region sample:handle-receipt
    public static string Describe(AuditReceipt receipt, string authoritativeWriterId, Web3AuditEvent entry)
    {
        if (!receipt.IsBoundTo(authoritativeWriterId, entry))
        {
            return "not a receipt for this event from the authoritative writer: ignore it";
        }

        if (receipt.IsCommittedFor(authoritativeWriterId, entry))
        {
            return "committed: the writer checked the durability settings or, where it makes no check, took the host's assertion";
        }

        return (receipt.Status, receipt.Reason) switch
        {
            (AuditReceiptStatus.Accepted, AuditReceiptReason.Retained) => "stored or handed on, but not verified durable (volatile, best-effort, or a durable writer that could not verify)",
            (AuditReceiptStatus.Accepted, AuditReceiptReason.DuplicateRetry) => "an identical event is already stored, but not verified durable (volatile, best-effort, or a durable writer that could not verify)",
            (AuditReceiptStatus.Failed, AuditReceiptReason.Conflict) => "a different event owns this scope and event ID: fix the caller",
            (AuditReceiptStatus.Failed, AuditReceiptReason.EventTooLarge) => "larger than the writer's per-event limit: this append stored nothing",
            (AuditReceiptStatus.Failed, AuditReceiptReason.Cancelled) => "cancelled: this append stored nothing",
            (AuditReceiptStatus.Failed, AuditReceiptReason.Saturated) => "the writer is at its admission limit: this append stored nothing, so retry later with backoff",
            (AuditReceiptStatus.Failed, AuditReceiptReason.StorageUnavailable) => "the storage could not be used: this append stored nothing",
            (AuditReceiptStatus.Unknown, _) => "ambiguous: it may or may not be stored, so reconcile by scope and event ID",
            _ => "no specific reason: check Status; FAILED stored nothing, ACCEPTED stored it or handed it on",
        };
    }
    #endregion

    #region sample:jsonl-quick-start
    public static async Task<AuditReceipt> RecordToAFileAsync(string directory, Web3AuditEvent decision)
    {
        // One writer owns the directory for as long as it lives. A host creates it once, shares it and disposes it when it stops:
        // a second writer on the same directory fails with an IOException.
        using JsonlAuditWriter writer = new(new JsonlAuditWriterOptions { DirectoryPath = directory });

        AuditReceipt receipt = await writer.WriteAsync(decision, CancellationToken.None);

        // ACCEPTED with Retained means the line is in the file and handed to the operating system. It is never COMMITTED, so a
        // route that requires durable evidence cannot use this writer.
        return receipt;
    }
    #endregion

    #region sample:jsonl-options
    public static JsonlAuditWriter SmallJsonlWriterForATest(string directory) => new(new JsonlAuditWriterOptions
    {
        DirectoryPath = directory,
        MaxFileBytes = 1024 * 1024,
        MaxTotalBytes = 8 * 1024 * 1024,
        MaxFileAge = TimeSpan.FromDays(7),
        WriterId = "jsonl:test",
    });
    #endregion

    #region sample:jsonl-read
    public static (List<(string Scope, string EventId)> Keys, List<int> UnreadableLines) ReadAuditKeys(string path)
    {
        // Open with sharing: the writer may still hold the file, and on Windows a reader must allow it to.
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using MemoryStream copy = new();
        stream.CopyTo(copy);
        ReadOnlyMemory<byte> bytes = copy.ToArray();

        HashSet<(string, string)> seen = [];
        List<(string Scope, string EventId)> keys = [];
        List<int> unreadable = [];
        int start = 0;
        int lineNumber = 0;
        while (true)
        {
            int length = bytes.Span[start..].IndexOf((byte)'\n');
            if (length < 0)
            {
                // Whatever follows the last newline is an incomplete line, left by a write that failed part way. Skip it.
                break;
            }

            ReadOnlyMemory<byte> text = bytes.Slice(start, length);
            start += length + 1;
            lineNumber++;

            try
            {
                using JsonDocument line = JsonDocument.Parse(text);
                string? scope = line.RootElement.GetProperty("scope").GetString();
                string? eventId = line.RootElement.GetProperty("eventId").GetString();

                // The same event can appear more than once (a retry outside the writer's recent-key window, or after a restart).
                // Collapse by scope and event ID, and keep the first.
                if (scope is null || eventId is null)
                {
                    unreadable.Add(lineNumber);
                }
                else if (seen.Add((scope, eventId)))
                {
                    keys.Add((scope, eventId));
                }
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                // The writer does not write such a line: something else changed the file. Report it and read on.
                unreadable.Add(lineNumber);
            }
        }

        return (keys, unreadable);
    }
    #endregion

    #region sample:ef-context-and-factory
    // The host owns its context, its model and its migrations. The package defines no context.
    public sealed class HostDbContext(DbContextOptions<HostDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.AddWeb3Auditing(); // maps web3_audit_events; it creates nothing
        }
    }

    // The writer asks the factory for a clean context on its own connection for every write.
    public sealed class HostDbContextFactory(string connectionString) : IDbContextFactory<HostDbContext>
    {
        public HostDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<HostDbContext>().UseSqlite(connectionString).Options);
    }
    #endregion

    #region sample:ef-write-and-gate
    public static async Task<bool> RecordDurablyThenMayDispatchAsync(IDbContextFactory<HostDbContext> factory, Web3AuditEvent decision)
    {
        // Create the writer once and share it. It is safe to call from many threads; it bounds how many writes wait.
        EfAuditWriter<HostDbContext> writer = new(factory, new EfAuditWriterOptions { WriterId = "ef:main-store" });

        AuditReceipt receipt = await writer.WriteAsync(decision, CancellationToken.None);

        // COMMITTED only when the writer established that a successful save is durable. On a SQLite file that means synchronous is
        // FULL or EXTRA on the writer's own connection, and EXTRA when the journal mode is delete. Anything else is ACCEPTED,
        // FAILED or UNKNOWN: withhold a gated action.
        return receipt.IsCommittedFor("ef:main-store", decision);
    }
    #endregion

    #region sample:ef-sqlite-committed
    // synchronous belongs to one connection and Microsoft.Data.Sqlite has no connection string keyword for it, so a host that keeps the
    // delete journal sets it at every opening: AddInterceptors(new SynchronousExtraInterceptor()) on the audit context's options.
    public sealed class SynchronousExtraInterceptor : DbConnectionInterceptor
    {
        public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
        {
            using DbCommand command = SynchronousExtra(connection);
            command.ExecuteNonQuery();
        }

        public override async Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            using DbCommand command = SynchronousExtra(connection);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        private static DbCommand SynchronousExtra(DbConnection connection)
        {
            DbCommand command = connection.CreateCommand();
            command.CommandText = "PRAGMA synchronous=EXTRA";
            command.CommandTimeout = 5; // seconds: the writer's CommandTimeout does not reach this command
            return command;
        }
    }

    // The alternative: the database file keeps the WAL journal mode, so it is set once and not at every opening.
    public static async Task<string?> SwitchToWriteAheadLoggingAsync(string connectionString)
    {
        await using SqliteConnection connection = new(connectionString);
        await connection.OpenAsync();
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=WAL";
        return (string?)await command.ExecuteScalarAsync(); // "wal" when it took effect; it can also throw
    }
    #endregion

    #region sample:ef-stage
    public static async Task SaveBusinessChangesWithTheAuditRowAsync(HostDbContext db, Web3AuditEvent decision)
    {
        // ... the host's own changes on db ...

        db.StageWeb3Audit(decision); // tracks one row. Nothing is saved, and there is no receipt.

        // The audit row commits or rolls back with the business changes. This is not independent, durable evidence.
        await db.SaveChangesAsync();
    }
    #endregion

    #region sample:ef-read-rows
    public static async Task<List<string>> ListAnOperationAsync(EfAuditReader<HostDbContext> reader, string trustedScope, string operationId)
    {
        List<string> lines = [];
        string? cursor = null;
        do
        {
            // The scope comes from the authenticated principal, never from the request. Dispose every page.
            using AuditRowPage page = await reader.ReadRowsByOperationAsync(trustedScope, operationId, cursor: cursor);
            if (page.Status != AuditReadStatus.Success)
            {
                // A refused read says nothing about what is stored. It is not an empty result, and reading its contents throws.
                throw new InvalidOperationException("The audit read failed: " + page.Status);
            }

            for (int i = 0; i < page.Count; i++)
            {
                AuditRow row = page[i];

                // GetEventId allocates a string. row.EventIdUtf8 costs nothing and is valid until the page is disposed.
                lines.Add($"{row.ItemOrdinal} {row.Kind} {row.Disposition} {row.GetEventId()}");
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null);

        return lines;
    }
    #endregion

    #region sample:ef-read-event
    public static async Task<Web3AuditEvent?> FindAsync(EfAuditReader<HostDbContext> reader, string trustedScope, string eventId, CancellationToken cancellationToken)
    {
        // Every column of the row is checked against its canonical record before the event is returned.
        AuditEventPage page = await reader.ReadEventAsync(trustedScope, eventId, cancellationToken);
        if (page.Status != AuditReadStatus.Success)
        {
            throw new InvalidOperationException("The audit read failed: " + page.Status);
        }

        return page.Events.IsEmpty ? null : page.Events[0];
    }
    #endregion

    #region sample:ef-reader
    public static EfAuditReader<HostDbContext> CreateReader(string readConnectionString)
    {
        // Create the reader once and share it. A pooled factory saves a new context on every read, and one of its own, beside the
        // writer's, keeps the two apart. Disposal of the factory is the host's.
        PooledDbContextFactory<HostDbContext> factory = new(
            new DbContextOptionsBuilder<HostDbContext>().UseSqlite(readConnectionString).Options);

        return new EfAuditReader<HostDbContext>(factory, new EfAuditReaderOptions { MaxConcurrentReads = 8, ReadTimeout = TimeSpan.FromSeconds(5) });
    }
    #endregion

    #region sample:durable-gate
    public static bool MayDispatch(AuditReceipt receipt, string authoritativeWriterId, Web3AuditEvent decision)
    {
        // Only a COMMITTED receipt, issued under the authoritative writer's identity, for exactly this event, counts.
        // A memory writer never satisfies this, so a route that needs durable evidence withholds the action.
        return receipt.IsCommittedFor(authoritativeWriterId, decision);
    }
    #endregion

    #region sample:require-durable-writer
    public static void RequireDurableWriter(IAuditWriter writer, string configuredWriterId)
    {
        // Run once when the route is configured, so a wrong writer stops the host from starting instead of surprising a request.
        // The members describe the writer. They do not prove anything: a writer can report any level, so MayDispatch below
        // (receipt.IsCommittedFor) stays the gate on every action.
        if (writer.Durability != AuditWriterDurability.Durable)
        {
            // Unspecified (an older writer), Volatile (memory) and BestEffortPersistent (a file) can never satisfy this route.
            throw new InvalidOperationException($"A route that requires durable evidence cannot use a writer that reports {writer.Durability}.");
        }

        if (!string.Equals(writer.WriterId, configuredWriterId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The writer does not report the identity configured for this route.");
        }
    }
    #endregion

    #region sample:fake-durable-writer
    // A test-only stand-in for a durable writer, so a gate test can obtain a COMMITTED receipt.
    // It reports Durable and its identity, so it also passes the configuration check.
    public sealed class FakeDurableWriter(string writerId) : IAuditWriter
    {
        public string? WriterId => writerId;

        public AuditWriterDurability Durability => AuditWriterDurability.Durable;

        public ValueTask<AuditReceipt> WriteAsync(Web3AuditEvent entry, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new AuditReceipt(AuditReceiptStatus.Committed, AuditReceiptReason.Retained, writerId, entry));
    }
    #endregion

    #region sample:writer-skeleton
    // The shape of a writer: idempotent by (scope, event ID), conflict on different content, a receipt built from the event.
    // This sketch keeps events in a dictionary and claims COMMITTED only because the dictionary stands in for durable storage.
    public sealed class SketchWriter(string writerId) : IAuditWriter
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<(string Scope, string EventId), Web3AuditEvent> _stored = [];

        // Describe the writer. The types must match the interface exactly (string? and AuditWriterDurability), or the
        // member silently falls back to the default. A writer that returns COMMITTED reports Durable, and no other level may.
        public string? WriterId => writerId;

        public AuditWriterDurability Durability => AuditWriterDurability.Durable;

        public ValueTask<AuditReceipt> WriteAsync(Web3AuditEvent entry, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(entry);
            if (cancellationToken.IsCancellationRequested)
            {
                // Nothing was dispatched, so this is a known failure, not UNKNOWN.
                return ValueTask.FromResult(new AuditReceipt(AuditReceiptStatus.Failed, AuditReceiptReason.Cancelled, writerId, entry));
            }

            lock (_gate)
            {
                if (_stored.TryGetValue((entry.Scope, entry.EventId), out Web3AuditEvent? existing))
                {
                    // A durable writer reads the stored content back before it claims COMMITTED for a retry.
                    return ValueTask.FromResult(existing.Equals(entry)
                        ? new AuditReceipt(AuditReceiptStatus.Committed, AuditReceiptReason.DuplicateRetry, writerId, entry)
                        : new AuditReceipt(AuditReceiptStatus.Failed, AuditReceiptReason.Conflict, writerId, entry));
                }

                _stored.Add((entry.Scope, entry.EventId), entry);
                return ValueTask.FromResult(new AuditReceipt(AuditReceiptStatus.Committed, AuditReceiptReason.Retained, writerId, entry));
            }
        }
    }
    #endregion

    #region sample:reject-invalid
    public static bool TryBuildVerification(string scope, string eventId, out Web3AuditEvent? entry)
    {
        try
        {
            entry = new Web3AuditEvent(
                Web3AuditEventKind.Verification,
                scope,
                "security.engine",
                eventId,
                "op-0003",
                0,
                "attempt-1",
                DateTimeOffset.UtcNow);
            return true;
        }
        catch (ArgumentException)
        {
            // Nothing was created. The rejected value is not in the exception message.
            entry = null;
            return false;
        }
    }
    #endregion
}
