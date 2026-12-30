using System.Data.Common;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace EccentricWare.Web3.Auditing.Tests.Diagnostics;

/// <summary>The rate limit every diagnostic shares, with a clock the test moves, and what of an exception may be logged.</summary>
[TestClass]
public sealed class LogSignalTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 26, 10, 0, 0, TimeSpan.Zero);

    private static void Raise(LogSignal signal, ILogger logger, List<long> suppressed, int occurrences = 1) =>
        signal.Raise(logger, suppressed, static (_, entries, count) => entries.Add(count), occurrences);

    [TestMethod]
    [Timeout(60_000)]
    public void ASignal_LogsAtOnce_ThenOnceAMinute_WithTheNumberItDidNotLog()
    {
        ManualClock clock = new(Start);
        LogSignal signal = new(clock);
        CapturingLogger logger = new();
        List<long> entries = [];

        for (int i = 0; i < 10_000; i++)
        {
            Raise(signal, logger, entries);
        }

        CollectionAssert.AreEqual(new long[] { 0 }, entries);
        clock.Advance(TimeSpan.FromMinutes(1) - TimeSpan.FromTicks(1));
        Raise(signal, logger, entries);
        Assert.HasCount(1, entries, "one tick short of a minute");

        clock.Advance(TimeSpan.FromTicks(1));
        Raise(signal, logger, entries);
        CollectionAssert.AreEqual(new long[] { 0, 10_000 }, entries, "9,999 of the burst and the one a tick short");

        clock.Advance(TimeSpan.FromHours(1));
        Raise(signal, logger, entries);
        CollectionAssert.AreEqual(new long[] { 0, 10_000, 0 }, entries, "nothing is carried twice");
    }

    [TestMethod]
    [Timeout(60_000)]
    public void SeveralOccurrencesInOneCall_AreOneEntry_ThatCountsTheOthers()
    {
        ManualClock clock = new(Start);
        LogSignal signal = new(clock);
        List<long> entries = [];

        Raise(signal, new CapturingLogger(), entries, occurrences: 5);

        CollectionAssert.AreEqual(new long[] { 4 }, entries);
    }

    [TestMethod]
    [Timeout(60_000)]
    public void ADisabledLevel_CountsNothing_AndReadsNoClock()
    {
        ManualClock clock = new(Start);
        LogSignal signal = new(clock);
        CapturingLogger logger = new() { MinimumLevel = LogLevel.Error };
        List<long> entries = [];

        for (int i = 0; i < 100; i++)
        {
            Raise(signal, logger, entries);
        }

        Assert.IsEmpty(entries);
        Assert.AreEqual(0, clock.TimestampsRead);
        Assert.IsTrue(logger.LevelsAsked.All(level => level == LogLevel.Warning));
        logger.MinimumLevel = LogLevel.Warning;
        Raise(signal, logger, entries);
        CollectionAssert.AreEqual(new long[] { 0 }, entries);
    }

    [TestMethod]
    [Timeout(60_000)]
    public void WhateverTheLoggerThrows_StaysInside()
    {
        LogSignal signal = new(new ManualClock(Start));
        List<long> entries = [];

        Raise(signal, new CapturingLogger { ThrowOnIsEnabled = new InvalidOperationException() }, entries);
        signal.Raise<object?>(new CapturingLogger(), null, static (_, _, _) => throw new NotSupportedException("sink"));

        Assert.IsEmpty(entries);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ConcurrentOccurrences_GiveOneEntryInAMinute_AndNoneIsLostFromTheCount()
    {
        ManualClock clock = new(Start);
        LogSignal signal = new(clock);
        CapturingLogger logger = new();
        List<long> entries = [];

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            for (int i = 0; i < 10_000; i++)
            {
                Raise(signal, logger, entries);
            }
        })));

        Assert.HasCount(1, entries);
        clock.Advance(TimeSpan.FromMinutes(1));
        Raise(signal, logger, entries);
        Assert.HasCount(2, entries);
        Assert.AreEqual(80_001L, entries.Sum() + entries.Count, "each occurrence is one entry or counted in one");
    }

    // TimeProvider.GetElapsedTime reads the frequency, and the signal calls it between reading when it last logged and claiming the
    // next entry: the one place where another caller can get in between, here without a second thread.
    private sealed class OvertakingClock : TimeProvider
    {
        public long Ticks { get; set; } = Start.UtcTicks;

        public Action? Overtake { get; set; }

        public override long TimestampFrequency
        {
            get
            {
                Action? overtake = Overtake;
                Overtake = null;
                overtake?.Invoke();
                return TimeSpan.TicksPerSecond;
            }
        }

        public override long GetTimestamp() => Ticks;
    }

    [TestMethod]
    [Timeout(60_000)]
    public void ACallerOvertakenWhileItClaimsTheMinutesEntry_LogsNothing_AndMovesNoWindow()
    {
        OvertakingClock clock = new();
        LogSignal signal = new(clock);
        CapturingLogger logger = new();
        List<long> entries = [];
        Raise(signal, logger, entries);
        clock.Ticks += TimeSpan.TicksPerMinute;
        long overtaken = clock.Ticks;
        clock.Overtake = () =>
        {
            clock.Ticks += 10 * TimeSpan.TicksPerSecond;
            Raise(signal, logger, entries);
        };

        Raise(signal, logger, entries);

        Assert.IsNull(clock.Overtake, "the other caller never ran, so this test proves nothing");
        CollectionAssert.AreEqual(new long[] { 0, 1 }, entries, "one entry for the minute, which counts the caller that lost it");

        // The minute runs from the winner's entry, not from the time the loser read.
        clock.Ticks = overtaken + TimeSpan.TicksPerMinute;
        Raise(signal, logger, entries);
        Assert.HasCount(2, entries);
        clock.Ticks += 10 * TimeSpan.TicksPerSecond;
        Raise(signal, logger, entries);
        CollectionAssert.AreEqual(new long[] { 0, 1, 1 }, entries);
    }

    [TestMethod]
    [Timeout(60_000)]
    public void ALoggerThatThrowsFromLog_LosesThatEntry_AndWhatItWouldHaveCounted()
    {
        ManualClock clock = new(Start);
        LogSignal signal = new(clock);
        CapturingLogger logger = new();
        List<long> entries = [];
        Raise(signal, logger, entries);
        Raise(signal, logger, entries, occurrences: 5);
        clock.Advance(TimeSpan.FromMinutes(1));

        signal.Raise<object?>(logger, null, static (_, _, _) => throw new NotSupportedException("sink"));
        clock.Advance(TimeSpan.FromMinutes(1));
        Raise(signal, logger, entries);

        CollectionAssert.AreEqual(new long[] { 0, 0 }, entries, "the five and the one of the failed entry are not reported again");
    }

    [TestMethod]
    [Timeout(60_000)]
    public void EveryWarning_AllocatesNothing_WhileItsLevelIsDisabled()
    {
        DiscardingLogger off = new(enabled: false);
        ManualClock clock = new(Start);
        EfWriterLog writer = new(off, clock, "ef:alloc");
        EfReaderLog reader = new(off, clock);
        JsonlWriterLog jsonl = new(off, clock, "jsonl:alloc");
        IOException error = new("injected");
        JsonlFaults faults = default;
        faults.IncompleteTail.Add(null);
        faults.WriteFailed.Add(error);
        faults.CloseFailed.Add(error);
        faults.RetentionFailed.Add(error);
        faults.StorageUnavailable.Add(error);
        faults.QuotaDeleted.Add(null);
        (string Name, Action<int> Call)[] calls =
        [
            ("saturated", _ => writer.Saturated()),
            ("storage unavailable", _ =>
            {
                writer.NoteUnavailable(error);
                writer.StorageUnavailable();
            }),
            ("durability not verified", _ => writer.DurabilityNotVerified("provider")),
            ("unknown", _ =>
            {
                writer.Note(error, error);
                writer.Unknown();
            }),
            ("refused read", _ => reader.Ended("Point", AuditReadStatus.StorageUnavailable, error)),
            ("integrity violation", _ => reader.Ended("Point", AuditReadStatus.IntegrityViolation, null, "provider")),
            ("slow read", _ => reader.Timed("Point", AuditReadStatus.Success, TimeSpan.FromSeconds(2))),
            ("JSONL faults", _ => jsonl.Report(faults)),
        ];

        foreach ((string name, Action<int> call) in calls)
        {
            Assert.AreEqual(0L, Allocations.SmallestBatch(call), name);
        }

        Assert.AreEqual(0L, off.Entries);
    }

    [TestMethod]
    [Timeout(60_000)]
    public void AnUnknownWriteNotedWhileWarningsAreDisabled_IsNotKept()
    {
        CapturingLogger logger = new() { MinimumLevel = LogLevel.Error };
        EfWriterLog writer = new(logger, new ManualClock(Start), "ef:noted");

        writer.Note(new IOException("injected"), null);
        logger.MinimumLevel = LogLevel.Warning;
        writer.Unknown();

        Assert.IsEmpty(logger.Entries);
        writer.Note(new IOException("injected"), null);
        writer.Unknown();
        Assert.AreEqual(2100, Assert.ContainsSingle(logger.Entries).Id.Id);
    }

    [TestMethod]
    [Timeout(60_000)]
    public void AStorageRefusalNotedWhileWarningsAreDisabled_IsNotKept()
    {
        CapturingLogger logger = new() { MinimumLevel = LogLevel.Error };
        EfWriterLog writer = new(logger, new ManualClock(Start), "ef:noted");

        writer.NoteUnavailable(new IOException("injected"));
        logger.MinimumLevel = LogLevel.Warning;
        writer.StorageUnavailable();

        Assert.IsEmpty(logger.Entries);
        writer.NoteUnavailable(new IOException("injected"));
        writer.StorageUnavailable();
        Assert.AreEqual(2103, Assert.ContainsSingle(logger.Entries).Id.Id);
    }

    private sealed class CodedException(string? sqlState, Exception? inner = null) : DbException("canary message: Key (scope)=(tenant-a) exists.", inner)
    {
        public override string? SqlState => sqlState;

        public override int ErrorCode => 19;
    }

    [TestMethod]
    [Timeout(60_000)]
    public void OfAnException_OnlyTheTypeName_AndADatabaseExceptionsCodes_AreDescribed()
    {
        Assert.AreEqual((null, null, null), LoggedException.Describe(null));
        Assert.AreEqual(("IOException", null, null), LoggedException.Describe(new IOException("canary")));
        Assert.AreEqual(("UnauthorizedAccessException", null, null), LoggedException.Describe(new UnauthorizedAccessException("canary", new IOException("canary"))), "the type that was thrown");
        Assert.AreEqual(("CodedException", 19, "23505"), LoggedException.Describe(new InvalidOperationException("canary", new CodedException("23505", new IOException()))));
    }

    [TestMethod]
    [Timeout(60_000)]
    public void ASqlStateThatIsNotFiveLettersOrDigits_IsNotPassedOn()
    {
        foreach (string? state in new[] { null, "", "2350", "235055", "23 05", "Key (scope)=(tenant-a)", "23-05" })
        {
            Assert.IsNull(LoggedException.Describe(new CodedException(state)).SqlState, state);
        }

        Assert.AreEqual("40P01", LoggedException.Describe(new CodedException("40P01")).SqlState);
    }

    [TestMethod]
    [Timeout(60_000)]
    public void AVeryDeepChain_IsNotWalkedForEver()
    {
        Exception chain = new CodedException("23505");
        for (int i = 0; i < 8; i++)
        {
            chain = new InvalidOperationException("wrapper", chain);
        }

        Assert.AreEqual(("InvalidOperationException", null, null), LoggedException.Describe(chain));
    }
}
