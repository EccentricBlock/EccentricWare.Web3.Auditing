using System.Diagnostics;

namespace EccentricWare.Web3.Auditing.Tests.Events;

[TestClass]
public sealed class Web3AuditEventRaceTests
{
    private const string Bad = "BAD\"\\\n";

    /// <summary>
    /// Regression test for a check-then-copy race: the code lists arrive as spans over caller-owned arrays, so a caller thread
    /// can change an element between validation and copy. An event must never hold a string that was not validated, whatever
    /// the caller does while the constructor runs.
    /// </summary>
    [TestMethod]
    [Timeout(30_000)]
    public async Task ACallerThreadFlippingTheArray_NeverGetsAnUnvalidatedStringIntoAnEvent()
    {
        string[] shared = ["GOOD", "OTHER"];
        long built = 0;
        long rejected = 0;
        long holdingBadString = 0;

        // The flipper is stopped and awaited however the loop ends, so an unexpected exception cannot leave it spinning.
        await BackgroundReaders.WhileRunningAsync(
            1,
            stop =>
            {
                bool toggle = false;
                while (!stop.IsCancellationRequested)
                {
                    toggle = !toggle;
                    shared[1] = toggle ? Bad : "OTHER";
                }
            },
            () =>
            {
                Stopwatch clock = Stopwatch.StartNew();
                while (clock.ElapsedMilliseconds < 1500)
                {
                    Web3AuditEvent e;
                    try
                    {
                        e = new Web3AuditEvent(
                            Web3AuditEventKind.Verification, "s", "p", "e", "o", 0, "a", EventSpec.Observed,
                            findingCodes: shared, gapCodes: shared, evidenceReferences: shared);
                    }
                    catch (ArgumentException)
                    {
                        rejected++;
                        continue;
                    }

                    built++;
                    if (HoldsBadString(e.FindingCodes) || HoldsBadString(e.GapCodes) || HoldsBadString(e.EvidenceReferences))
                    {
                        holdingBadString++;
                    }
                }

                return Task.CompletedTask;
            });

        Assert.IsGreaterThan(0, built, "the test never built an event, so it proved nothing");
        Assert.AreEqual(0, holdingBadString, $"{holdingBadString} of {built} events held a string that was never validated ({rejected} constructions were rejected)");

        static bool HoldsBadString(ImmutableArray<string> list) =>
            list.Any(s => s.Contains('"', StringComparison.Ordinal) || s.Contains('\\', StringComparison.Ordinal) || s.Contains('\n', StringComparison.Ordinal));
    }
}
