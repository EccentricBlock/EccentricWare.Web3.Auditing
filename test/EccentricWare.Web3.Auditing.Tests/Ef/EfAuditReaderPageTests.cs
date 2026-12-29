using System.Buffers;
using System.Diagnostics;
using System.Text;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;

namespace EccentricWare.Web3.Auditing.Tests.Ef;

/// <summary>The lifetime of a page of rows: its pooled buffer is cleared and returned once, and a disposed page shows nothing.</summary>
[TestClass]
public sealed class EfAuditReaderPageTests
{
    public TestContext TestContext { get; set; } = null!;

    private async Task<AuditRowPage> ReadAsync()
    {
        await using SqliteReadHost host = new();
        await host.SeedAsync([ReadEvents.Decision("tenant-a", "evt-canary-1"), ReadEvents.Decision("tenant-a", "evt-canary-2", at: 1, parent: "evt-canary-1")], TestContext.CancellationToken);
        return await host.Reader().ReadRowsByTimeAsync("tenant-a", ReadEvents.At(0), ReadEvents.At(10), cancellationToken: TestContext.CancellationToken);
    }

    // The size bounds in the command text count bytes in the database's encoding, and the limits are UTF-8 bytes. In a UTF-16 database
    // the longest values the writer stores take twice the limit and must still be read.
    [TestMethod]
    [Timeout(60_000)]
    public async Task InAUtf16Database_TheLongestStoredValuesAreStillRead()
    {
        await using SqliteReadHost host = new(sql => "PRAGMA encoding = 'UTF-16le';\n" + sql);
        Assert.AreEqual("UTF-16le", await host.ScalarAsync("PRAGMA encoding", TestContext.CancellationToken));
        // Sixty-four bytes each, broken up so that neither looks like a hash or a key.
        string eventId = string.Concat(Enumerable.Repeat("evt-", 16));
        string parent = string.Concat(Enumerable.Repeat("par-", 16));
        await host.SeedAsync([ReadEvents.Decision("tenant-a", eventId, parent: parent)], TestContext.CancellationToken);

        using AuditRowPage rows = await host.Reader().ReadRowAsync("tenant-a", eventId, TestContext.CancellationToken);
        AuditEventPage events = await host.Reader().ReadEventAsync("tenant-a", eventId, TestContext.CancellationToken);

        Assert.AreEqual((AuditReadStatus.Success, 1), (rows.Status, rows.Count));
        Assert.AreEqual((eventId, parent), (rows[0].GetEventId(), rows[0].GetParentEventId()));
        Assert.AreEqual(AuditReadStatus.Success, events.Status);
    }

    // Between the limit and twice the limit the command text lets a value through, so the decoder has to refuse it.
    [TestMethod]
    [Timeout(60_000)]
    public async Task AValueJustOverItsLimit_WhichTheCommandTextLetsThrough_IsCorrupt()
    {
        await using SqliteReadHost host = new();
        await host.SeedAsync([ReadEvents.Decision("tenant-a", "evt-1")], TestContext.CancellationToken);
        await host.TamperAsync("tenant-a", "evt-1", "producer", string.Concat(Enumerable.Repeat("prod-", 13)), TestContext.CancellationToken);

        using AuditRowPage rows = await host.Reader().ReadRowAsync("tenant-a", "evt-1", TestContext.CancellationToken);
        AuditEventPage events = await host.Reader().ReadEventAsync("tenant-a", "evt-1", TestContext.CancellationToken);

        Assert.AreEqual((AuditReadStatus.CorruptRecord, 0), (rows.Status, rows.Count));
        Assert.AreEqual(AuditReadStatus.CorruptRecord, events.Status);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ADisposedPage_ShowsNoRow_ThroughTheIndexerOrAViewTakenBefore()
    {
        AuditRowPage page = await ReadAsync();
        AuditRow row = page[1];
        page.Dispose();

        Assert.Throws<ObjectDisposedException>(() => page[0]);
        foreach (Action use in new Action[]
        {
            () => _ = row.Scope,
            () => _ = row.EventIdUtf8.Length,
            () => _ = row.ProducerUtf8.Length,
            () => _ = row.OperationIdUtf8.Length,
            () => _ = row.AttemptIdUtf8.Length,
            () => _ = row.ParentEventIdUtf8.Length,
            () => _ = row.ItemOrdinal,
            () => _ = row.Kind,
            () => _ = row.ObservedAt,
            () => _ = row.Disposition,
            () => _ = row.ObservedOutcome,
            () => _ = row.ActionWithheld,
            () => _ = row.ContentFingerprint,
            () => _ = row.SchemaVersion,
            () => row.GetEventId(),
            () => row.GetProducer(),
            () => row.GetOperationId(),
            () => row.GetAttemptId(),
            () => row.GetParentEventId(),
        })
        {
            Assert.Throws<ObjectDisposedException>(use);
        }

        Assert.AreEqual((AuditReadStatus.Success, 2), (page.Status, page.Count), "the outcome stays readable");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AnIndexOutsideThePage_IsOutOfRange()
    {
        using AuditRowPage page = await ReadAsync();

        Assert.Throws<ArgumentOutOfRangeException>(() => page[-1]);
        Assert.Throws<ArgumentOutOfRangeException>(() => page[2]);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Disposal_ClearsTheBuffer_SoTheNextReadCannotSeeTheRows()
    {
        AuditRowPage page = await ReadAsync();
        byte[] buffer = page.Buffer!;
        Assert.IsGreaterThanOrEqualTo(0, buffer.AsSpan().IndexOf("evt-canary-1"u8), "the rows are in the buffer");

        page.Dispose();

        Assert.IsNull(page.Buffer);
        Assert.IsFalse(buffer.AsSpan().ContainsAnyExcept((byte)0), "cleared before it went back to the pool");
    }

    [TestMethod]
    [Timeout(60_000)]
    public void ABufferOutgrownWhileThePageFills_IsClearedBeforeItGoesBack()
    {
        SyntheticReader reader = new(
            "tenant-a", new string('e', 64), new string('p', 64), new string('o', 64), 0L, new string('t', 64), "decision", 0L, new string('q', 64),
            "deny", null, true, "0123456789abcdef", 1L);
        using AuditRowPage page = new(new AuditReadFilter("tenant-a"), 16, postgres: true);
        byte[] first = page.Buffer!;

        for (int i = 0; i < 16; i++)
        {
            Assert.AreEqual(AuditReadStatus.Success, page.Add(reader));
        }

        Assert.AreNotSame(first, page.Buffer, "the rows outgrew the first buffer");
        Assert.IsFalse(first.AsSpan().ContainsAnyExcept((byte)0));
        Assert.AreEqual(new string('e', 64), page[0].GetEventId());
        Assert.AreEqual(new string('q', 64), page[15].GetParentEventId());
    }

    // A database does not return a row outside the range it was asked for unless something is wrong with it, so the check is put to
    // the decoder directly.
    [TestMethod]
    [Timeout(60_000)]
    [DataRow(2L, 100L, AuditReadStatus.Success)]
    [DataRow(4L, 199L, AuditReadStatus.Success)]
    [DataRow(1L, 100L, AuditReadStatus.IntegrityViolation)]
    [DataRow(5L, 100L, AuditReadStatus.IntegrityViolation)]
    [DataRow(2L, 99L, AuditReadStatus.IntegrityViolation)]
    [DataRow(2L, 200L, AuditReadStatus.IntegrityViolation)]
    public void ARowOutsideTheAskedRange_IsRefused_HoweverItCameBack(long item, long observedAt, AuditReadStatus expected)
    {
        SyntheticReader reader = new("tenant-a", "evt-1", "producer", "op-1", item, "attempt-1", "decision", observedAt, null, "deny", null, true, "0123456789abcdef", 1L);
        using AuditRowPage page = new(
            new AuditReadFilter("tenant-a") { MinItemOrdinal = 2, MaxItemOrdinal = 4, FirstMillisecond = 100, LastMillisecond = 199 }, 1, postgres: true);

        Assert.AreEqual(expected, page.Add(reader));
        Assert.AreEqual(expected == AuditReadStatus.Success ? 1 : 0, page.Count);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ASecondDisposal_ReturnsNothingTwice_SoNoTwoRentersShareTheBuffer()
    {
        AuditRowPage page = await ReadAsync();
        int length = page.Buffer!.Length;

        page.Dispose();
        page.Dispose();

        byte[] first = ArrayPool<byte>.Shared.Rent(length);
        byte[] second = ArrayPool<byte>.Shared.Rent(length);
        Assert.AreNotSame(first, second);
        ArrayPool<byte>.Shared.Return(first);
        ArrayPool<byte>.Shared.Return(second);
    }

    // The threads dispose one page at the same moment, then each rents before any returns, on its own thread, because the pool keeps a
    // returned array for the thread that returned it. A buffer returned twice is then held by two of them.
    // What this catches: a disposal that reads the buffer, is delayed, and only then forgets it, whose second caller returns it again.
    // What it may miss: the same two steps with nothing between them. That window is a few instructions wide, so a pass is not proof
    // that the disposal is atomic; the exchange in Dispose is what makes it so.
    // The rounds are also bounded by time, so on contended processors the test ends with fewer of them.
    [TestMethod]
    [Timeout(60_000)]
    public void DisposalsFromManyThreadsAtOnce_NeverGiveOneBufferToTwoRenters()
    {
        const int Threads = 4;
        const int Rounds = 5_000;
        const int Capacity = 16;
        AuditReadFilter filter = new("tenant-a");
        int length;
        using (AuditRowPage probe = new(filter, Capacity, postgres: true))
        {
            length = probe.Buffer!.Length;
        }

        AuditRowPage page = null!;
        byte[][] bytes = new byte[Threads][];
        AuditRowPage.Row[][] rows = new AuditRowPage.Row[Threads][];
        bool shared = false;
        bool stop = false; // decided by this thread alone, before the last signal of a round, so the barrier counts stay matched
        using Barrier barrier = new(Threads + 1);
        Thread[] disposers = Enumerable.Range(0, Threads).Select(n => new Thread(() =>
        {
            while (!stop)
            {
                barrier.SignalAndWait(); // the page is ready
                page.Dispose();
                barrier.SignalAndWait(); // every disposal has ended
                bytes[n] = ArrayPool<byte>.Shared.Rent(length);
                rows[n] = ArrayPool<AuditRowPage.Row>.Shared.Rent(Capacity);
                barrier.SignalAndWait(); // every thread holds its arrays
                barrier.SignalAndWait(); // they were compared

                // An array that two threads hold is not returned: it would stay in the pool twice for the tests that follow.
                if (!shared)
                {
                    ArrayPool<byte>.Shared.Return(bytes[n]);
                    ArrayPool<AuditRowPage.Row>.Shared.Return(rows[n]);
                }
            }
        }) { IsBackground = true }).ToArray();
        Array.ForEach(disposers, thread => thread.Start());

        int buffers = Threads;
        int rowArrays = Threads;
        Stopwatch clock = Stopwatch.StartNew();
        for (int round = 0; !stop; round++)
        {
            page = new(filter, Capacity, postgres: true);
            barrier.SignalAndWait();
            barrier.SignalAndWait();
            barrier.SignalAndWait();
            buffers = bytes.Distinct().Count();
            rowArrays = rows.Distinct().Count();
            shared = buffers != Threads || rowArrays != Threads;
            stop = shared || round + 1 >= Rounds || clock.Elapsed > TimeSpan.FromSeconds(5);
            barrier.SignalAndWait();
        }

        Array.ForEach(disposers, thread => thread.Join());
        Assert.AreEqual((Threads, Threads), (buffers, rowArrays), "distinct buffers and row arrays among the threads that rented");
    }

    // Rent and construction are on one thread with nothing between them, so the pool hands the page the array just returned to it.
    // The test asserts that it did: without that it would prove nothing.
    [TestMethod]
    [Timeout(60_000)]
    public void ABufferLeftDirtyByAnotherUser_NeverShowsInAPage()
    {
        SyntheticReader reader = new(
            "tenant-a", "evt-1", "producer", "op-1", 0L, "attempt-1", "decision", 0L, "evt-0", "deny", null, true, "0123456789abcdef", 1L);
        AuditReadFilter filter = new("tenant-a");
        int size;
        using (AuditRowPage probe = new(filter, 4, postgres: true))
        {
            size = probe.Buffer!.Length;
        }

        byte[] dirty = ArrayPool<byte>.Shared.Rent(size);
        dirty.AsSpan().Fill((byte)'X');
        ArrayPool<byte>.Shared.Return(dirty);

        using AuditRowPage page = new(filter, 4, postgres: true);
        Assert.AreSame(dirty, page.Buffer, "the page rents the dirtied array");
        Assert.AreEqual(AuditReadStatus.Success, page.Add(reader));
        Assert.AreEqual(AuditReadStatus.Success, page.Add(reader));

        for (int i = 0; i < 2; i++)
        {
            AuditRow row = page[i];
            CollectionAssert.AreEqual(
                new[] { "evt-1", "producer", "op-1", "attempt-1", "evt-0" },
                new[]
                {
                    Encoding.UTF8.GetString(row.EventIdUtf8), Encoding.UTF8.GetString(row.ProducerUtf8), Encoding.UTF8.GetString(row.OperationIdUtf8),
                    Encoding.UTF8.GetString(row.AttemptIdUtf8), Encoding.UTF8.GetString(row.ParentEventIdUtf8),
                });
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public void ADefaultRow_IsARowOfNoPage_AndEveryMemberSaysSo()
    {
        AuditRow row = default;

        foreach (System.Reflection.PropertyInfo property in typeof(AuditRow).GetProperties().Where(p => !p.PropertyType.IsByRefLike))
        {
            System.Reflection.TargetInvocationException thrown = Assert.Throws<System.Reflection.TargetInvocationException>(() => property.GetValue(row), property.Name);
            Assert.IsInstanceOfType<InvalidOperationException>(thrown.InnerException, property.Name);
        }

        foreach (Action use in new Action[]
        {
            () => _ = row.EventIdUtf8.Length,
            () => _ = row.ProducerUtf8.Length,
            () => _ = row.OperationIdUtf8.Length,
            () => _ = row.AttemptIdUtf8.Length,
            () => _ = row.ParentEventIdUtf8.Length,
            () => row.GetEventId(),
            () => row.GetProducer(),
            () => row.GetOperationId(),
            () => row.GetAttemptId(),
            () => row.GetParentEventId(),
        })
        {
            Assert.Throws<InvalidOperationException>(use);
        }
    }
}
