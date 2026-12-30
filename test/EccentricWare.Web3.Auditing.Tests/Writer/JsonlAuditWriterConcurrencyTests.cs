using System.Text.Json;

namespace EccentricWare.Web3.Auditing.Tests.Writer;

/// <summary>
/// Admission, cancellation while waiting, waiting for a write in progress on dispose, and concurrent producers. The writer
/// is synchronous, so each concurrent call runs on a thread of its own; every thread a test starts is awaited, and the gate that
/// holds a write open is released, in a <c>finally</c> however the test ends.
/// </summary>
[TestClass]
public sealed class JsonlAuditWriterConcurrencyTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(20);

    private static Task<AuditReceipt> OnAThread(JsonlAuditWriter writer, Web3AuditEvent entry, CancellationToken token = default) =>
        Task.Factory.StartNew(() => writer.WriteAsync(entry, token).ResultBlocking(), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static void WaitUntil(Func<bool> condition, string what)
    {
        DateTime deadline = DateTime.UtcNow + WaitLimit;
        while (!condition())
        {
            Assert.IsLessThan(deadline, DateTime.UtcNow, $"timed out waiting for {what}");
            Thread.Sleep(1);
        }
    }

    // Holds the first write inside the stream, runs the body, and always releases the gate and awaits every thread.
    private static async Task WithAWriteHeldOpenAsync(int maxWaitingWrites, Func<JsonlHarness, FaultInjector, List<Task>, Task> body, int maxEventBytes = JsonlAuditWriterOptions.DefaultMaxEventBytes)
    {
        using FaultInjector faults = new();
        using ManualResetEventSlim gate = new(false);
        faults.WriteGate = gate;
        using JsonlHarness harness = JsonlHarness.Create(dir => new JsonlAuditWriterOptions { DirectoryPath = dir, MaxWaitingWrites = maxWaitingWrites, MaxEventBytes = maxEventBytes }, faults);
        List<Task> threads = [];
        bool bodyFailed = true;
        try
        {
            threads.Add(OnAThread(harness.Writer, TestEvents.Numbered(0)));
            Assert.IsTrue(await faults.WriteEntered.WaitAsync(WaitLimit), "the first write never reached the file");
            await body(harness, faults, threads);
            bodyFailed = false;
        }
        finally
        {
            // Always open the gate and await every thread. If the body failed, its exception is the one worth reporting.
            gate.Set();
            try
            {
                await Task.WhenAll(threads);
            }
            catch (Exception) when (bodyFailed)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public void WritesThatArriveTogether_AreNeverAdmittedBeyondTheLimit()
    {
        // The callers are released at once, again and again, so that two of them reach the admission counter together: a check
        // followed by a separate increment then admits both. With no waiting place, one write at a time is admitted.
        const int Rounds = 500;
        int callers = Math.Clamp(Environment.ProcessorCount, 2, 8);
        Web3AuditEvent[] events = [.. Enumerable.Range(0, Rounds).Select(i => TestEvents.Numbered(i))];
        using FaultInjector faults = new();
        using ManualResetEventSlim gate = new(false);
        faults.WriteGate = gate;
        using JsonlHarness harness = JsonlHarness.Create(dir => new JsonlAuditWriterOptions { DirectoryPath = dir, MaxWaitingWrites = 0 }, faults);
        int ready = 0;
        int released = 0;
        int refused = 0;
        int returned = 0;
        bool stop = false;

        void Caller()
        {
            for (int round = 1; round <= Rounds; round++)
            {
                SpinWait idle = default;
                while (Volatile.Read(ref released) < round)
                {
                    if (Volatile.Read(ref stop))
                    {
                        return;
                    }

                    idle.SpinOnce();
                }

                // The callers then meet: they spin without giving up the processor, so that the last to arrive finds the others
                // running and they all go on together. The occasional yield lets a machine with too few processors go on.
                Interlocked.Increment(ref ready);
                for (int spins = 1; Volatile.Read(ref ready) < callers; spins++)
                {
                    if (Volatile.Read(ref stop))
                    {
                        return;
                    }

                    if (spins % 10_000 == 0)
                    {
                        Thread.Yield();
                    }
                }

                if (harness.Writer.WriteAsync(events[round - 1], CancellationToken.None).ResultBlocking().Reason == AuditReceiptReason.Saturated)
                {
                    Interlocked.Increment(ref refused);
                }

                Interlocked.Increment(ref returned);
            }
        }

        Thread[] threads = [.. Enumerable.Range(0, callers).Select(_ => new Thread(Caller) { IsBackground = true })];
        Array.ForEach(threads, t => t.Start());
        try
        {
            for (int round = 1; round <= Rounds; round++)
            {
                gate.Reset();
                refused = 0;
                returned = 0;
                ready = 0;
                Volatile.Write(ref released, round);

                // Every caller is now refused or held: the admitted one in the file, any other admitted one behind the lock.
                WaitUntil(() => Volatile.Read(ref refused) + harness.Writer.InFlightWrites == callers, "every caller to be refused or admitted");
                Assert.AreEqual(1, callers - Volatile.Read(ref refused), $"round {round}: more writes were admitted than the limit allows");

                gate.Set();
                WaitUntil(() => Volatile.Read(ref returned) == callers, "every caller to return");
            }
        }
        finally
        {
            Volatile.Write(ref stop, true);
            gate.Set();
            Array.ForEach(threads, t => t.Join(WaitLimit));
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task BeyondMaxWaitingWrites_AWriteIsFailedAsSaturated_BeforeAnythingIsBuiltOrTouched()
    {
        await WithAWriteHeldOpenAsync(
            2,
            async (harness, faults, threads) =>
            {
                // One write is held inside the file; two more fill the waiting places.
                threads.Add(OnAThread(harness.Writer, TestEvents.Numbered(1)));
                threads.Add(OnAThread(harness.Writer, TestEvents.Numbered(2)));
                WaitUntil(() => harness.Writer.InFlightWrites == 3, "the writer and two waiters to be admitted");
                int opensBefore = faults.Opens;
                int writesBefore = faults.Writes;
                string[] filesBefore = [.. harness.Files().Select(f => f.Name)];

                // Every further call is refused at once (this thread would block if it were admitted).
                List<AuditReceipt> refused = [];
                for (int i = 3; i < 8; i++)
                {
                    refused.Add(await harness.Writer.WriteAsync(TestEvents.Numbered(i), CancellationToken.None));
                }

                foreach (AuditReceipt receipt in refused)
                {
                    Assert.AreEqual(AuditReceiptStatus.Failed, receipt.Status);
                    Assert.AreEqual(AuditReceiptReason.Saturated, receipt.Reason);
                }

                Assert.AreEqual(3, harness.Writer.InFlightWrites, "a refused write takes no admission");
                Assert.AreEqual(opensBefore, faults.Opens, "no file was opened");
                Assert.AreEqual(writesBefore, faults.Writes, "no write was started");
                CollectionAssert.AreEqual(filesBefore, harness.Files().Select(f => f.Name).ToArray(), "no file appeared");

                // GetStatistics takes the writer's lock, which the held write owns, so read the counters once it has finished.
                faults.WriteGate!.Set();
                await Task.WhenAll(threads);
                JsonlAuditWriterStatistics s = harness.Writer.GetStatistics();
                Assert.AreEqual(5, s.SaturatedWrites);
                Assert.AreEqual(3, s.AppendedEvents, "the held write and the two waiters were all written");
            });
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ARefusedWrite_NeverTouchesTheLineBuffer_SoTheWriteInProgressIsWrittenIntact()
    {
        // The line buffer is shared. A write that built its line before it was admitted would overwrite the bytes of the write that
        // is held open, and a corrupted line would reach the file when the gate opens.
        using FaultInjector faults = new();
        using ManualResetEventSlim gate = new(false);
        faults.WriteGate = gate;
        using JsonlHarness harness = JsonlHarness.Create(dir => new JsonlAuditWriterOptions { DirectoryPath = dir, MaxWaitingWrites = 0 }, faults);
        Web3AuditEvent held = TestEvents.Numbered(100);
        List<Task<AuditReceipt>> threads = [];
        try
        {
            threads.Add(OnAThread(harness.Writer, held));
            Assert.IsTrue(await faults.WriteEntered.WaitAsync(WaitLimit));

            for (int i = 200; i < 210; i++)
            {
                AuditReceipt refused = await harness.Writer.WriteAsync(TestEvents.Numbered(i), CancellationToken.None);
                Assert.AreEqual(AuditReceiptReason.Saturated, refused.Reason);
            }
        }
        finally
        {
            gate.Set();
            await Task.WhenAll(threads);
        }

        Assert.AreEqual(AuditReceiptReason.Retained, threads[0].Result.Reason);
        Assert.IsTrue(JsonlHarness.ExpectedLine(held).AsSpan().SequenceEqual(harness.Files().Single().Bytes), "the held write reached the file unchanged");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task APreCancelledToken_ReturnsAtOnce_WhileAWriteIsHeldOpen()
    {
        // A pre-cancelled token is refused before the lock, so it does not wait for the write in progress. (An oversized event is
        // checked inside the lock, after the key lookup, as in the memory writer, so it does wait.)
        await WithAWriteHeldOpenAsync(
            4,
            async (harness, faults, threads) =>
            {
                Task<AuditReceipt> cancelled = OnAThread(harness.Writer, TestEvents.Numbered(1), new CancellationToken(true));
                threads.Add(cancelled);

                Task first = await Task.WhenAny(cancelled, Task.Delay(TimeSpan.FromSeconds(10)));

                Assert.AreSame(cancelled, first, "a refusal that needs no lock must not wait for the write in progress");
                Assert.AreEqual(AuditReceiptReason.Cancelled, cancelled.Result.Reason);
                Assert.AreEqual(1, harness.Writer.InFlightWrites, "only the held write is still inside");
            });
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ACallWaitingForTheLock_WhenTheWriterIsDisposed_ThrowsObjectDisposed_WritesNothing_AndReleasesItsAdmission()
    {
        // The writer is disposed (by the write in progress, on its own thread, which the lock allows) while a call waits for the
        // lock. Which of two blocked threads takes a lock next is not defined, so a Dispose started on another thread could lose
        // to the waiter and make this test flaky. Disposing from inside the held write makes the order certain.
        await WithAWriteHeldOpenAsync(
            1,
            async (harness, faults, threads) =>
            {
                // Dispose runs reentrantly inside the held write (the lock is reentrant), which makes the lock hand-off deterministic.
                // The held write's own receipt then becomes Unknown (its file was closed under it); this test does not assert it.
                faults.AfterWrite = harness.Writer.Dispose;
                Task<AuditReceipt> waiter = OnAThread(harness.Writer, TestEvents.Numbered(1));
                threads.Add(Task.WhenAny(waiter)); // awaited by the helper without rethrowing the waiter's exception
                WaitUntil(() => harness.Writer.InFlightWrites == 2, "the waiter to be admitted");
                int opensBefore = faults.Opens;
                int filesBefore = harness.Files().Count;

                faults.WriteGate!.Set(); // the held write finishes, disposing the writer, and the waiter takes the lock

                await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => waiter);
                await Task.WhenAll(threads);
                Assert.AreEqual(opensBefore, faults.Opens, "no file was opened for the waiter");
                Assert.HasCount(filesBefore, harness.Files());
                Assert.HasCount(1, harness.AllLines(), "only the held write's line is in the file");
                Assert.AreEqual(0, harness.Writer.InFlightWrites, "the waiter's admission was released although it threw");
                using JsonlAuditWriter next = new(new JsonlAuditWriterOptions { DirectoryPath = harness.Path });
                Assert.IsNotNull(next, "the directory lock is free");
            });
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task WithNoWaitingPlaces_OnlyTheWriteInProgressIsAdmitted()
    {
        await WithAWriteHeldOpenAsync(
            0,
            async (harness, faults, threads) =>
            {
                AuditReceipt refused = await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

                Assert.AreEqual(AuditReceiptReason.Saturated, refused.Reason);
                Assert.AreEqual(1, harness.Writer.InFlightWrites);
            });
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task OnceTheHeldWriteFinishes_TheWaitersAreWritten_AndASaturatedEventCanBeRetried()
    {
        using FaultInjector faults = new();
        using ManualResetEventSlim gate = new(false);
        faults.WriteGate = gate;
        using JsonlHarness harness = JsonlHarness.Create(dir => new JsonlAuditWriterOptions { DirectoryPath = dir, MaxWaitingWrites = 2 }, faults);
        List<Task<AuditReceipt>> threads = [];
        AuditReceipt refused;
        try
        {
            threads.Add(OnAThread(harness.Writer, TestEvents.Numbered(0)));
            Assert.IsTrue(await faults.WriteEntered.WaitAsync(WaitLimit));
            threads.Add(OnAThread(harness.Writer, TestEvents.Numbered(1)));
            threads.Add(OnAThread(harness.Writer, TestEvents.Numbered(2)));
            WaitUntil(() => harness.Writer.InFlightWrites == 3, "two waiters");
            refused = await harness.Writer.WriteAsync(TestEvents.Numbered(3), CancellationToken.None);
        }
        finally
        {
            gate.Set();
            await Task.WhenAll(threads);
        }

        AuditReceipt[] results = await Task.WhenAll(threads);
        Assert.IsTrue(results.All(r => r.Status == AuditReceiptStatus.Accepted && r.Reason == AuditReceiptReason.Retained));
        Assert.AreEqual(AuditReceiptReason.Saturated, refused.Reason);
        Assert.AreEqual(0, harness.Writer.InFlightWrites, "every admission was released");
        Assert.HasCount(3, harness.AllLines());
        Assert.AreEqual(System.Text.Encoding.UTF8.GetString(JsonlHarness.ExpectedLine(TestEvents.Numbered(0))).TrimEnd('\n'), harness.AllLines()[0], "the held write is first");

        // The refused event was never written or remembered: sending it now writes it.
        AuditReceipt retry = await harness.Writer.WriteAsync(TestEvents.Numbered(3), CancellationToken.None);
        Assert.AreEqual(AuditReceiptReason.Retained, retry.Reason);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ATokenCancelledWhileTheCallWaits_IsFailedAsCancelled_AndNothingIsWritten()
    {
        using CancellationTokenSource cts = new();
        await WithAWriteHeldOpenAsync(
            1,
            async (harness, faults, threads) =>
            {
                Task<AuditReceipt> waiter = OnAThread(harness.Writer, TestEvents.Numbered(1), cts.Token);
                threads.Add(waiter);
                WaitUntil(() => harness.Writer.InFlightWrites == 2, "the waiter to be admitted");

                await cts.CancelAsync();
                faults.WriteGate!.Set(); // the held write finishes, the waiter takes the lock and sees the cancellation

                AuditReceipt receipt = await waiter;
                Assert.AreEqual(AuditReceiptStatus.Failed, receipt.Status);
                Assert.AreEqual(AuditReceiptReason.Cancelled, receipt.Reason);
                Assert.HasCount(1, harness.AllLines(), "only the held write is in the file");
                Assert.AreEqual(1, harness.Writer.GetStatistics().CancelledWrites);
                Assert.AreEqual(AuditReceiptReason.Retained, (await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None)).Reason, "the cancelled event never entered the window");
            });
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Dispose_WaitsForTheWriteInProgress_ThenReleasesTheDirectory()
    {
        await WithAWriteHeldOpenAsync(
            0,
            async (harness, faults, threads) =>
            {
                Task disposing = Task.Factory.StartNew(harness.Writer.Dispose, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                threads.Add(disposing);

                await Task.Delay(200);
                Assert.IsFalse(disposing.IsCompleted, "Dispose must not close the file under a write in progress");

                faults.WriteGate!.Set();
                await disposing.WaitAsync(WaitLimit);

                using JsonlAuditWriter next = new(new JsonlAuditWriterOptions { DirectoryPath = harness.Path });
                Assert.HasCount(1, harness.AllLines(), "the held write completed before the file was closed");
            });
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task ConcurrentProducers_EveryLineIsCompleteAndParseable_AndTheCountMatchesWhatWasAccepted()
    {
        const int producers = 8;
        const int perProducer = 300;
        int line = TestEvents.Numbered(0).GetCanonicalEncodedSize() + 1;
        long quota = 1_000_000_000;
        using JsonlHarness harness = JsonlHarness.Create(dir => new JsonlAuditWriterOptions
        {
            DirectoryPath = dir,
            MaxEventBytes = line - 1,
            MaxFileBytes = 25L * line, // many rotations while producers run
            MaxTotalBytes = quota,
            MaxWaitingWrites = producers,
            RecentKeyWindow = producers * perProducer,
        });
        using Barrier barrier = new(producers + 3);
        long violations = 0;
        long accepted = 0;

        await BackgroundReaders.WhileRunningAsync(
            2,
            stop =>
            {
                Assert.IsTrue(barrier.SignalAndWait(WaitLimit, stop), "a thread did not reach the barrier");
                while (!stop.IsCancellationRequested)
                {
                    JsonlAuditWriterStatistics s = harness.Writer.GetStatistics();
                    if (s.TotalBytesOnDisk > quota
                        || s.CurrentFileBytes > 25L * line
                        || s.AppendedBytes != s.AppendedEvents * line
                        || s.TotalBytesOnDisk < s.CurrentFileBytes
                        || s.IsDegraded)
                    {
                        Interlocked.Increment(ref violations);
                    }
                }
            },
            async () =>
            {
                Task[] threads = [.. Enumerable.Range(0, producers).Select(p => Task.Factory.StartNew(
                    () =>
                    {
                        Assert.IsTrue(barrier.SignalAndWait(WaitLimit), "a thread did not reach the barrier");
                        for (int i = 0; i < perProducer; i++)
                        {
                            Web3AuditEvent entry = TestEvents.Numbered((p * perProducer) + i);
                            AuditReceipt receipt = harness.Writer.WriteAsync(entry, CancellationToken.None).ResultBlocking();
                            if (receipt.Status == AuditReceiptStatus.Accepted && receipt.Reason == AuditReceiptReason.Retained && receipt.IsBoundTo(harness.Writer.WriterId, entry))
                            {
                                Interlocked.Increment(ref accepted);
                            }
                            else
                            {
                                Interlocked.Increment(ref violations);
                            }
                        }
                    },
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default))];

                Assert.IsTrue(barrier.SignalAndWait(WaitLimit), "a thread did not reach the barrier");
                await Task.WhenAll(threads);
            });

        Assert.AreEqual(0, Interlocked.Read(ref violations));
        Assert.AreEqual((long)producers * perProducer, Interlocked.Read(ref accepted));
        HashSet<string> keys = [];
        int lines = 0;
        foreach (AuditFileView file in harness.Files())
        {
            Assert.IsTrue(file.EndsComplete, $"{file.Name} ends in a newline");
            Assert.IsLessThanOrEqualTo(25 * line, file.Bytes.Length);
            foreach (byte[] bytes in file.CompleteLines())
            {
                using JsonDocument doc = JsonDocument.Parse(bytes);
                Assert.IsTrue(keys.Add(doc.RootElement.GetProperty("scope").GetString() + "/" + doc.RootElement.GetProperty("eventId").GetString()), "no event is written twice");
                lines++;
            }
        }

        Assert.AreEqual(producers * perProducer, lines, "the number of lines is the number of accepted writes");
        JsonlAuditWriterStatistics final = harness.Writer.GetStatistics();
        Assert.AreEqual((long)producers * perProducer, final.AppendedEvents);
        Assert.AreEqual(0, final.SaturatedWrites);
        Assert.IsFalse(final.IsDegraded);
        Assert.AreEqual(harness.BytesOnDisk(), final.TotalBytesOnDisk);
        Assert.AreEqual(0, harness.Writer.InFlightWrites);
        Assert.AreEqual(0, BackgroundReaders.Running, "no reader thread was left running");
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task ConcurrentProducersBeyondTheAdmissionLimit_GetOnlyAcceptedOrSaturated_AndEveryAcceptedLineIsIntact()
    {
        const int producers = 8;
        const int perProducer = 200;
        using JsonlHarness harness = JsonlHarness.Create(dir => new JsonlAuditWriterOptions { DirectoryPath = dir, MaxWaitingWrites = 1 });
        using Barrier barrier = new(producers + 1);
        long[] acceptedPerProducer = new long[producers];
        long other = 0;

        Task[] threads = [.. Enumerable.Range(0, producers).Select(p => Task.Factory.StartNew(
            () =>
            {
                Assert.IsTrue(barrier.SignalAndWait(WaitLimit), "a thread did not reach the barrier");
                for (int i = 0; i < perProducer; i++)
                {
                    AuditReceipt receipt = harness.Writer.WriteAsync(TestEvents.Numbered((p * perProducer) + i), CancellationToken.None).ResultBlocking();
                    if (receipt is { Status: AuditReceiptStatus.Accepted, Reason: AuditReceiptReason.Retained })
                    {
                        acceptedPerProducer[p]++;
                    }
                    else if (receipt is not { Status: AuditReceiptStatus.Failed, Reason: AuditReceiptReason.Saturated })
                    {
                        Interlocked.Increment(ref other);
                    }
                }
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default))];

        // The producers are finite and are always awaited. The barrier wait has a limit, so a missing thread cannot hang this one.
        try
        {
            Assert.IsTrue(barrier.SignalAndWait(WaitLimit), "a thread did not reach the barrier");
        }
        finally
        {
            await Task.WhenAll(threads);
        }

        Assert.AreEqual(0, Interlocked.Read(ref other), "only ACCEPTED or FAILED/Saturated");
        long accepted = acceptedPerProducer.Sum();
        JsonlAuditWriterStatistics s = harness.Writer.GetStatistics();
        Assert.AreEqual(accepted, s.AppendedEvents);
        Assert.AreEqual((long)producers * perProducer, s.AppendedEvents + s.SaturatedWrites);
        Assert.HasCount((int)accepted, harness.AllLines());
        foreach (string line in harness.AllLines())
        {
            using JsonDocument doc = JsonDocument.Parse(line);
            Assert.AreEqual(JsonValueKind.Object, doc.RootElement.ValueKind);
        }

        Assert.AreEqual(0, harness.Writer.InFlightWrites);
    }
}
