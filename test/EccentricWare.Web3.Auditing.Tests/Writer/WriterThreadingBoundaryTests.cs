using System.Reflection;

namespace EccentricWare.Web3.Auditing.Tests.Writer;

/// <summary>
/// The rule "no queue of writes, no timer, no <c>Task.Run</c>" for the writers outside the EF namespace (JSONL, memory and log mirror), held on the code the writers
/// run, not only on the types of their fields. A field scan cannot see a <c>Task.Run</c> or a <c>new Timer</c> inside a method, so
/// this reads the IL of every method of each writer, its nested types, its lambdas (compiler-generated nested types) and its
/// state machines, with the scanner that holds the same rule for the EF writer. It sees a call, <c>newobj</c> or field access the
/// IL names directly. It does not follow a call into another type, and it does not see reflection by name.
/// </summary>
[TestClass]
public sealed class WriterThreadingBoundaryTests
{
    private static readonly Type[] WriterTypes = [typeof(JsonlAuditWriter), typeof(MemoryAuditWriter), typeof(LogMirrorAuditWriter)];

    // The reason a member the IL uses starts work on another thread or sets a timer, or null when it does not.
    private static string? StartsWork(MemberInfo used)
    {
        Type? declaring = used.DeclaringType;
        if (declaring is null)
        {
            return null;
        }

        Type owner = declaring.IsGenericType ? declaring.GetGenericTypeDefinition() : declaring;
        string name = used.Name;
        if (owner == typeof(ThreadPool) || owner == typeof(Parallel) || owner == typeof(TaskFactory) || owner == typeof(TaskFactory<>))
        {
            return $"{owner.Name}.{name}";
        }

        if (owner == typeof(System.Threading.Timer) || owner == typeof(System.Timers.Timer) || owner == typeof(PeriodicTimer))
        {
            return $"{owner.FullName}.{name}";
        }

        if (owner == typeof(Thread) && name is ".ctor" or "Start" or "UnsafeStart")
        {
            return $"Thread.{name}";
        }

        if ((owner == typeof(Task) || owner == typeof(Task<>)) && name is "Run" or "get_Factory" or "Start" or "ContinueWith" or "Yield" or "Delay" or ".ctor")
        {
            return $"Task.{name}";
        }

        if (owner == typeof(TimeProvider) && name == "CreateTimer")
        {
            return "TimeProvider.CreateTimer";
        }

        if (owner == typeof(CancellationTokenSource) && name == "CancelAfter")
        {
            return "CancellationTokenSource.CancelAfter";
        }

        return null;
    }

    private static List<string> Offences(Type type) =>
        [.. ReferenceScanner.UsedMembers(type).Select(m => (Member: m, Reason: StartsWork(m))).Where(x => x.Reason is not null).Select(x => $"{type.FullName} uses {x.Reason}")];

    [TestMethod]
    [Timeout(60_000)]
    public void TheWritersOutsideEf_NeverStartATaskThreadTimerOrParallelWork_InAnyMethodLambdaOrStateMachine()
    {
        List<string> offences = [.. WriterTypes.SelectMany(Offences)];

        Assert.IsEmpty(offences, string.Join(Environment.NewLine, offences));
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheDiagnostics_SpaceTheirEntriesByTimestamps_NeverByATimerOrAnotherThread()
    {
        Type[] diagnostics =
        [
            .. new[] { "LogSignal", "JsonlWriterLog", "LoggedException" }.Select(name => typeof(Web3AuditEvent).Assembly.GetType("EccentricWare.Web3.Auditing." + name, throwOnError: true)!),
            .. new[] { "EfWriterLog", "EfReaderLog" }.Select(name => typeof(Web3AuditEvent).Assembly.GetType("EccentricWare.Web3.Auditing.EntityFrameworkCore." + name, throwOnError: true)!),
        ];

        List<string> offences = [.. diagnostics.SelectMany(Offences)];

        Assert.IsEmpty(offences, string.Join(Environment.NewLine, offences));
        Assert.IsTrue(ReferenceScanner.UsedMembers(diagnostics[0]).Any(m => m.Name == nameof(TimeProvider.GetTimestamp)), "the scan reads the limiter's own calls");
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheScan_ReadsTheWritersOwnCalls_SoAClean_ResultProvesSomething()
    {
        foreach (Type writer in WriterTypes)
        {
            MemberInfo[] used = [.. ReferenceScanner.UsedMembers(writer)];

            Assert.IsTrue(used.Any(m => m.DeclaringType == typeof(ValueTask) && m.Name == nameof(ValueTask.FromResult)), $"{writer.Name}: the scan must see the ValueTask.FromResult every write returns");
            // The mirror holds no state between writes, so it has no lock: its own landmark is the level check, and the messages it
            // nests are part of what is scanned.
            if (writer == typeof(LogMirrorAuditWriter))
            {
                Assert.IsTrue(used.Any(m => m.Name == nameof(Microsoft.Extensions.Logging.ILogger.IsEnabled)), $"{writer.Name}: and its level check");
                Assert.IsTrue(used.Any(m => m.DeclaringType == typeof(Microsoft.Extensions.Logging.LoggerMessage)), $"{writer.Name}: and its generated messages");
            }
            else
            {
                Assert.IsTrue(used.Any(m => m.DeclaringType == typeof(Lock)), $"{writer.Name}: and its lock");
            }
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheScan_FindsEveryKindOfForbiddenCall_InAnOffender_IncludingLambdasAndStateMachines()
    {
        string[] reasons = [.. Offences(typeof(Offender))];

        foreach (string expected in new[]
        {
            "Task.Run", "Task.get_Factory", "TaskFactory.StartNew", "Thread..ctor", "Thread.Start", "ThreadPool.QueueUserWorkItem", "Parallel.For",
            "System.Threading.Timer..ctor", "System.Threading.PeriodicTimer..ctor", "TimeProvider.CreateTimer", "Task.ContinueWith", "Task.Delay", "Task.Yield",
            "CancellationTokenSource.CancelAfter", "System.Timers.Timer..ctor",
        })
        {
            Assert.IsTrue(
                reasons.Any(r => r.EndsWith(expected, StringComparison.Ordinal)) || reasons.Any(r => r.Contains(expected, StringComparison.Ordinal)),
                $"the scan did not report {expected}: {string.Join("; ", reasons)}");
        }

    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheScan_FindsAForbiddenCall_ThatLivesOnlyInALambdaOrOnlyInAStateMachine()
    {
        // The call is in a compiler-generated nested type, not in the method the author wrote.
        Assert.IsTrue(Offences(typeof(LambdaOnlyOffender)).Any(o => o.EndsWith("System.Threading.Timer..ctor", StringComparison.Ordinal)), "a timer made inside a lambda");
        Assert.IsTrue(Offences(typeof(LambdaOnlyOffender)).Any(o => o.EndsWith("Task.Run", StringComparison.Ordinal)), "Task.Run inside a lambda that captures a local");
        Assert.IsTrue(Offences(typeof(StateMachineOnlyOffender)).Any(o => o.EndsWith("Task.Delay", StringComparison.Ordinal)), "Task.Delay inside an async state machine");
    }

    private sealed class LambdaOnlyOffender
    {
        public static Func<System.Threading.Timer> Timer() => () => new System.Threading.Timer(_ => { });

        public static Func<Task> Capturing(int value) => () => Task.Run(() => value);
    }

    private sealed class StateMachineOnlyOffender
    {
        public static async Task WaitsAsync(Task other)
        {
            await other.ConfigureAwait(false);
            await Task.Delay(1).ConfigureAwait(false);
        }
    }

    // Deliberately wrong code, scanned and never run: it proves the scan sees each construct the rule forbids.
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2008", Justification = "Never run: scanned for the calls it makes.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000", Justification = "Never run.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822", Justification = "Never run.")]
    private sealed class Offender
    {
        public Task RunsATask() => Task.Run(() => { });

        public Task RunsInAnInnerLambda()
        {
            Func<Task> outer = () => Task.Run(() => 1);
            return outer();
        }

        public async Task Awaits() => await Task.Run(() => { }).ConfigureAwait(false);

        public System.Threading.Timer MakesATimer() => new System.Threading.Timer(_ => { });

        public System.Timers.Timer MakesAnotherTimer() => new System.Timers.Timer();

        public PeriodicTimer MakesAPeriodicTimer() => new PeriodicTimer(TimeSpan.FromSeconds(1));

        public object FromAProvider(TimeProvider provider) => provider.CreateTimer(_ => { }, null, TimeSpan.Zero, TimeSpan.Zero);

        public void StartsAThread() => new Thread(() => { }).Start();

        public bool Queues() => ThreadPool.QueueUserWorkItem(_ => { });

        public ParallelLoopResult Loops() => Parallel.For(0, 1, _ => { });

        public Task Starts() => Task.Factory.StartNew(() => { });

        public Task Continues(Task task) => task.ContinueWith(_ => { }, TaskScheduler.Default);

        public Task Delays() => Task.Delay(1);

        public Task Yields()
        {
            _ = Task.Yield();
            return Task.CompletedTask;
        }

        public void Cancels(CancellationTokenSource source) => source.CancelAfter(1);
    }
}
