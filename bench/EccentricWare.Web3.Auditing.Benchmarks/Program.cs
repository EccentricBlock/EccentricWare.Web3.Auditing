using BenchmarkDotNet.Running;
using EccentricWare.Web3.Auditing.Benchmarks;

// `dotnet run -c Release --project bench/... -- retained [writes]` runs the sustained-eviction scenario.
// Anything else goes to BenchmarkDotNet, for example `-- --filter '*Append*'`.
if (args.Length > 0 && args[0] == "retained")
{
    int writes = args.Length > 1 && int.TryParse(args[1], out int parsed) && parsed > 0 ? parsed : 1_000_000;
    RetainedCapacityScenario.Run(writes);
    return 0;
}

BenchmarkSwitcher.FromAssembly(typeof(AppendBenchmarks).Assembly).Run(args);
return 0;
