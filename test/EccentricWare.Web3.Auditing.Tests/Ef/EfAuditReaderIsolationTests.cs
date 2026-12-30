using System.Globalization;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;

namespace EccentricWare.Web3.Auditing.Tests.Ef;

/// <summary>
/// A column whose collation equates different strings must not give one scope another's rows. Each pair of strings is first put to
/// the database: where it says they are equal, the read must end in <see cref="AuditReadStatus.IntegrityViolation"/> with nothing
/// returned; where it says they differ, the read returns the caller's own rows only. SQLite runs with <c>NOCASE</c> on the three key
/// columns, PostgreSQL with a non-deterministic ICU collation on them.
/// </summary>
[TestClass]
public sealed class EfAuditReaderIsolationTests
{
    private const int Limit = PostgresFixture.TestTimeout;

    // Level 1 compares base letters only: case, width, accents and the dot of a capital I all fall away.
    private const string Collation = "audit_loose";

    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Token => TestContext.CancellationToken;

    // ASCII case, a prefix, and (where the runtime admits them) fullwidth letters against ASCII and a dotted capital I against i.
    private static IEnumerable<(string Mine, string Theirs)> Pairs()
    {
        yield return ("acme", "Acme");
        yield return ("acme", "acme2");
        if (TestEnv.RuntimeCanNormalise)
        {
            yield return ("acme", "\uFF41\uFF43\uFF4D\uFF45");
            yield return ("i", "\u0130");
        }
    }

    [TestMethod]
    [Timeout(Limit)]
    public async Task OnSqlite_ANocaseColumnNeverGivesAReadAnotherScopesOrKeysRows()
    {
        await using SqliteReadHost host = new(script => script
            .Replace("\"scope\" TEXT NOT NULL", "\"scope\" TEXT NOT NULL COLLATE NOCASE", StringComparison.Ordinal)
            .Replace("\"event_id\" TEXT NOT NULL", "\"event_id\" TEXT NOT NULL COLLATE NOCASE", StringComparison.Ordinal)
            .Replace("\"operation_id\" TEXT NOT NULL", "\"operation_id\" TEXT NOT NULL COLLATE NOCASE", StringComparison.Ordinal));
        List<string> equated = await IsolationAsync(host, async (a, b) => Convert.ToInt64(await host.ScalarAsync("SELECT @a = @b COLLATE NOCASE", Token, ("@a", a), ("@b", b)), CultureInfo.InvariantCulture) == 1);

        // NOCASE folds ASCII letters only, so the matrix must have had exactly one equated pair, or the test proves less than it says.
        CollectionAssert.AreEqual(new[] { "Acme" }, equated);
    }

    [TestMethod]
    [TestCategory(PostgresFixture.Category)]
    [Timeout(Limit)]
    public async Task OnPostgres_ANonDeterministicCollationNeverGivesAReadAnotherScopesOrKeysRows()
    {
        PostgresScope empty = await PostgresFixture.Durable.EmptyScopeAsync(Token);
        await using PostgresReadHost host = new(empty, empty.ConnectionString);
        await host.ExecuteAsync($"CREATE COLLATION {Collation} (provider = icu, locale = 'und-u-ks-level1', deterministic = false)", Token);
        string script = AuditSqlScripts.Read(AuditSqlScripts.PostgresPath).Replace("COLLATE \"C\"", "COLLATE " + Collation, StringComparison.Ordinal);
        await AuditSqlScripts.ApplyToPostgresAsync(empty.ConnectionString, script, Token);

        List<string> equated = await IsolationAsync(host, async (a, b) => (bool)(await host.ScalarAsync($"SELECT @a = @b COLLATE {Collation}", Token, ("@a", a), ("@b", b)))!);

        CollectionAssert.AreEqual(
            TestEnv.RuntimeCanNormalise ? new[] { "Acme", "\uFF41\uFF43\uFF4D\uFF45", "\u0130" } : ["Acme"],
            equated,
            "the collation equates every pair but the prefix");
    }

    // PostgreSQL's column holds 64 characters, which can be more than the 64 bytes of an identifier. A stored scope that is the requested
    // one and one byte more must show itself as different, not be cut to the requested one.
    [TestMethod]
    [TestCategory(PostgresFixture.Category)]
    [Timeout(Limit)]
    public async Task OnPostgres_AStoredScopeOneByteLongerThanTheRequestedOne_ThatTheCollationEquates_IsNeverReturned()
    {
        TestEnv.RequireNonAsciiIdentifiers();
        PostgresScope empty = await PostgresFixture.Durable.EmptyScopeAsync(Token);
        await using PostgresReadHost host = new(empty, empty.ConnectionString);
        await host.ExecuteAsync("CREATE COLLATION audit_ignores_punctuation (provider = icu, locale = 'und-u-ka-shifted-ks-level3', deterministic = false)", Token);
        string script = AuditSqlScripts.Read(AuditSqlScripts.PostgresPath).Replace("COLLATE \"C\"", "COLLATE audit_ignores_punctuation", StringComparison.Ordinal);
        await AuditSqlScripts.ApplyToPostgresAsync(empty.ConnectionString, script, Token);
        string mine = new('\u00E9', 32);
        string theirs = mine + "-";
        Assert.IsTrue((bool)(await host.ScalarAsync("SELECT @a = @b COLLATE audit_ignores_punctuation", Token, ("@a", mine), ("@b", theirs)))!, "the collation equates them");
        await host.SeedAsync([ReadEvents.Decision("seed", "evt-theirs", at: 1)], Token);
        Assert.AreEqual(1, await host.ExecuteAsync("UPDATE web3_audit_events SET scope = @theirs", Token, ("@theirs", theirs)));
        EfAuditReader<AuditTestContext> reader = host.Reader();

        using AuditRowPage rows = await reader.ReadRowsByTimeAsync(mine, ReadEvents.At(0), ReadEvents.At(100), cancellationToken: Token);
        AuditEventPage validated = await reader.ReadEventsByTimeAsync(mine, ReadEvents.At(0), ReadEvents.At(100), cancellationToken: Token);

        PageAssert.Refused(AuditReadStatus.IntegrityViolation, rows);
        PageAssert.Refused(AuditReadStatus.IntegrityViolation, validated);
    }

    [TestMethod]
    [Timeout(Limit)]
    public async Task IntegrityViolations_CountsEveryReadThatMetAForeignRow_AndNoOtherOutcome()
    {
        await using SqliteReadHost host = new(script => script.Replace("\"scope\" TEXT NOT NULL", "\"scope\" TEXT NOT NULL COLLATE NOCASE", StringComparison.Ordinal));
        await host.SeedAsync([ReadEvents.Decision("acme", "evt-1", at: 1, operationId: "op-1")], Token);
        EfAuditReader<AuditTestContext> reader = host.Reader();
        EfAuditReader<AuditTestContext> other = host.Reader();
        DateTimeOffset from = ReadEvents.At(0);
        DateTimeOffset to = ReadEvents.At(100);

        // A row that matches, no row at all, a refused cursor and a cancelled read are no violation.
        using (AuditRowPage own = await reader.ReadRowAsync("acme", "evt-1", Token))
        {
            Assert.AreEqual(1, own.Count);
        }

        Assert.IsEmpty((await reader.ReadEventAsync("acme", "evt-none", Token)).Events);
        Assert.AreEqual(AuditReadStatus.InvalidCursor, (await reader.ReadEventsByTimeAsync("acme", from, to, cursor: "no", cancellationToken: Token)).Status);
        Assert.AreEqual(AuditReadStatus.Cancelled, (await reader.ReadEventAsync("acme", "evt-1", new CancellationToken(canceled: true))).Status);
        Assert.AreEqual(0L, reader.IntegrityViolations);

        // The database gives the other spelling the row, in each of the six queries: one violation a read.
        using (AuditRowPage point = await reader.ReadRowAsync("Acme", "evt-1", Token))
        {
            PageAssert.Refused(AuditReadStatus.IntegrityViolation, point);
        }

        Assert.AreEqual(1L, reader.IntegrityViolations);
        PageAssert.Refused(AuditReadStatus.IntegrityViolation, await reader.ReadEventAsync("Acme", "evt-1", Token));
        using (AuditRowPage rows = await reader.ReadRowsByOperationAsync("Acme", "op-1", cancellationToken: Token))
        {
            PageAssert.Refused(AuditReadStatus.IntegrityViolation, rows);
        }

        PageAssert.Refused(AuditReadStatus.IntegrityViolation, await reader.ReadEventsByOperationAsync("Acme", "op-1", cancellationToken: Token));
        using (AuditRowPage rows = await reader.ReadRowsByTimeAsync("Acme", from, to, cancellationToken: Token))
        {
            PageAssert.Refused(AuditReadStatus.IntegrityViolation, rows);
        }

        PageAssert.Refused(AuditReadStatus.IntegrityViolation, await reader.ReadEventsByTimeAsync("Acme", from, to, cancellationToken: Token));
        Assert.AreEqual(6L, reader.IntegrityViolations);

        // Another refusal that a stored row causes is not counted, and each reader counts its own.
        Assert.AreEqual(1, await host.ExecuteAsync("UPDATE web3_audit_events SET schema_version = 2", Token));
        Assert.AreEqual(AuditReadStatus.UnsupportedSchemaVersion, (await reader.ReadEventAsync("acme", "evt-1", Token)).Status);
        Assert.AreEqual(6L, reader.IntegrityViolations);
        Assert.AreEqual(0L, other.IntegrityViolations);
    }

    // Returns the other strings of the pairs that the database equates.
    private async Task<List<string>> IsolationAsync(ReadHost host, Func<string, string, Task<bool>> equates)
    {
        EfAuditReader<AuditTestContext> reader = host.Reader();
        DateTimeOffset from = ReadEvents.At(0);
        DateTimeOffset to = ReadEvents.At(1000);
        List<string> equated = [];
        int number = 0;
        foreach ((string mine, string theirs) in Pairs())
        {
            bool equal = await equates(mine, theirs);
            if (equal)
            {
                equated.Add(theirs);
            }

            string run = host.Scope + number++.ToString(CultureInfo.InvariantCulture) + "-";

            // The scope column: the other scope has the same operation and time, and event IDs of its own.
            string a = run + mine;
            string b = run + theirs;
            await host.SeedAsync([ReadEvents.Decision(a, "evt-a", at: 1), ReadEvents.Decision(b, "evt-b", at: 2)], Token);
            await AssertEveryQueryAsync(reader, a, "evt-b", "op-1", from, to, equal, ["evt-a"], mine + "|" + theirs);

            string walkA = run + "walk-" + mine;
            string walkB = run + "walk-" + theirs;
            await host.SeedAsync(
                [
                    ReadEvents.Decision(walkA, "w-1", at: 1, operationId: "op-walk", item: 0),
                    ReadEvents.Decision(walkA, "w-2", at: 2, operationId: "op-walk", item: 1),
                    ReadEvents.Decision(walkB, "w-3", at: 3, operationId: "op-walk", item: 2),
                ],
                Token);
            await AssertContinuationsAsync(reader, walkA, equal, mine + "|" + theirs);

            // The event ID column, for the point lookup: one scope, asked for the other spelling.
            string events = run + "events";
            await host.SeedAsync([ReadEvents.Decision(events, theirs + "x", at: 1)], Token);
            using (AuditRowPage point = await reader.ReadRowAsync(events, mine + "x", Token))
            {
                AssertRead(point.Status, () => point.Count, equal, 0, "event ID " + theirs);
            }

            AuditEventPage validated = await reader.ReadEventAsync(events, mine + "x", Token);
            AssertRead(validated.Status, () => validated.Events.Length, equal, 0, "event ID " + theirs);

            // The operation ID column.
            string operations = run + "operations";
            await host.SeedAsync([ReadEvents.Decision(operations, "evt-1", operationId: mine, at: 1), ReadEvents.Decision(operations, "evt-2", operationId: theirs, at: 2)], Token);
            using (AuditRowPage rows = await reader.ReadRowsByOperationAsync(operations, mine, cancellationToken: Token))
            {
                AssertRead(rows.Status, () => rows.Count, equal, 1, "operation " + theirs);
            }

            AuditEventPage byOperation = await reader.ReadEventsByOperationAsync(operations, mine, cancellationToken: Token);
            AssertRead(byOperation.Status, () => byOperation.Events.Length, equal, 1, "operation " + theirs);
        }

        Assert.IsGreaterThan(0, reader.IntegrityViolations, "the violations are counted");
        return equated;
    }

    // Continuations: the first page holds the caller's own row, and the pages after its cursor reach the other scope's where the
    // two are equated. The other scope's row sorts last, by time and by item.
    private async Task AssertContinuationsAsync(EfAuditReader<AuditTestContext> reader, string scope, bool equal, string pair)
    {
        DateTimeOffset from = ReadEvents.At(0);
        DateTimeOffset to = ReadEvents.At(1000);
        foreach ((string name, Func<string?, ValueTask<(AuditReadStatus Status, string[] Ids, string? Next)>> read) in new (string, Func<string?, ValueTask<(AuditReadStatus, string[], string?)>>)[]
        {
            ("rows by time", async cursor =>
            {
                using AuditRowPage page = await reader.ReadRowsByTimeAsync(scope, from, to, 1, cursor, Token);
                return page.Status == AuditReadStatus.Success
                    ? (page.Status, Enumerable.Range(0, page.Count).Select(i => page[i].GetEventId()).ToArray(), page.NextCursor)
                    : (page.Status, [], null);
            }),
            ("rows by operation", async cursor =>
            {
                using AuditRowPage page = await reader.ReadRowsByOperationAsync(scope, "op-walk", 1, cursor, cancellationToken: Token);
                return page.Status == AuditReadStatus.Success
                    ? (page.Status, Enumerable.Range(0, page.Count).Select(i => page[i].GetEventId()).ToArray(), page.NextCursor)
                    : (page.Status, [], null);
            }),
            ("events by time", async cursor =>
            {
                AuditEventPage page = await reader.ReadEventsByTimeAsync(scope, from, to, 1, cursor, Token);
                return page.Status == AuditReadStatus.Success
                    ? (page.Status, page.Events.Select(e => e.EventId).ToArray(), page.NextCursor)
                    : (page.Status, [], null);
            }),
            ("events by operation", async cursor =>
            {
                AuditEventPage page = await reader.ReadEventsByOperationAsync(scope, "op-walk", 1, cursor, cancellationToken: Token);
                return page.Status == AuditReadStatus.Success
                    ? (page.Status, page.Events.Select(e => e.EventId).ToArray(), page.NextCursor)
                    : (page.Status, [], null);
            }),
        })
        {
            (AuditReadStatus status, string[] ids, string? cursor) = await read(null);
            Assert.AreEqual(AuditReadStatus.Success, status, $"{pair}, {name}: the first page is the caller's own");
            List<string> walked = [.. ids];
            Assert.IsNotNull(cursor, $"{pair}, {name}");
            while (cursor is not null)
            {
                Assert.IsLessThan(5, walked.Count, $"{pair}, {name}: the walk does not end");
                (status, ids, cursor) = await read(cursor);
                walked.AddRange(ids);
            }

            Assert.AreEqual(equal ? AuditReadStatus.IntegrityViolation : AuditReadStatus.Success, status, $"{pair}, {name}");
            CollectionAssert.AreEqual(new[] { "w-1", "w-2" }, walked, $"{pair}, {name}: none of the other scope's rows");
        }
    }

    private async Task AssertEveryQueryAsync(
        EfAuditReader<AuditTestContext> reader,
        string scope,
        string theirEventId,
        string operation,
        DateTimeOffset from,
        DateTimeOffset to,
        bool equal,
        string[] mine,
        string pair)
    {
        // The point lookup asks for the other scope's event: one row where the scopes are equated, so a violation, else nothing.
        using (AuditRowPage point = await reader.ReadRowAsync(scope, theirEventId, Token))
        {
            AssertRead(point.Status, () => point.Count, equal, 0, pair);
        }

        AuditEventPage validated = await reader.ReadEventAsync(scope, theirEventId, Token);
        AssertRead(validated.Status, () => validated.Events.Length, equal, 0, pair);

        using AuditRowPage byOperation = await reader.ReadRowsByOperationAsync(scope, operation, cancellationToken: Token);
        using AuditRowPage byTime = await reader.ReadRowsByTimeAsync(scope, from, to, cancellationToken: Token);
        AuditEventPage eventsByOperation = await reader.ReadEventsByOperationAsync(scope, operation, cancellationToken: Token);
        AuditEventPage eventsByTime = await reader.ReadEventsByTimeAsync(scope, from, to, cancellationToken: Token);
        AssertRead(byOperation.Status, () => byOperation.Count, equal, mine.Length, pair);
        AssertRead(byTime.Status, () => byTime.Count, equal, mine.Length, pair);
        AssertRead(eventsByOperation.Status, () => eventsByOperation.Events.Length, equal, mine.Length, pair);
        AssertRead(eventsByTime.Status, () => eventsByTime.Events.Length, equal, mine.Length, pair);
        if (!equal)
        {
            CollectionAssert.AreEqual(mine, eventsByTime.Events.Select(e => e.EventId).ToArray(), pair);
        }
    }

    // Where the database equates the two, the page is refused and has no count; otherwise it holds the caller's own rows.
    private static void AssertRead(AuditReadStatus status, Func<int> count, bool equated, int own, string what)
    {
        Assert.AreEqual(equated ? AuditReadStatus.IntegrityViolation : AuditReadStatus.Success, status, what);
        if (equated)
        {
            Assert.ThrowsExactly<InvalidOperationException>(() => count(), what);
        }
        else
        {
            Assert.AreEqual(own, count(), what);
        }
    }
}
