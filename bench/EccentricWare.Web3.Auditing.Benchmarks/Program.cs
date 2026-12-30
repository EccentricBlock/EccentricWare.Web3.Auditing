using BenchmarkDotNet.Running;
using EccentricWare.Web3.Auditing.Benchmarks;

// `dotnet run -c Release --project bench/... -- retained [writes]` runs the sustained-eviction scenario.
// `-- contended [seconds]` measures one shared writer at 1, 8 and 32 threads.
// `-- jsonl-rotation [writes]` runs the JSONL writer under a small quota, so it rotates and deletes many times.
// `-- jsonl-start [constructions]` measures the JSONL constructor over directories that already hold files.
// `-- spike <name> <directory>` runs one exploratory measurement of the read and PostgreSQL work (Spikes/); some start a container.
// `-- read-path <directory> [phase...]` measures the read path and the EF write path on PostgreSQL (ReadPath/); it starts a container.
// Anything else goes to BenchmarkDotNet, for example `-- --filter '*Append*'`.
if (args.Length > 0 && args[0] == "retained")
{
    int writes = args.Length > 1 && int.TryParse(args[1], out int parsed) && parsed > 0 ? parsed : 1_000_000;
    RetainedCapacityScenario.Run(writes);
    return 0;
}

if (args.Length > 0 && args[0] == "contended")
{
    double seconds = args.Length > 1 && double.TryParse(args[1], System.Globalization.CultureInfo.InvariantCulture, out double parsedSeconds) && parsedSeconds > 0 ? parsedSeconds : 3;
    ContendedScenario.Run(seconds);
    return 0;
}

if (args.Length > 0 && args[0] == "jsonl-rotation")
{
    int writes = args.Length > 1 && int.TryParse(args[1], out int parsed) && parsed > 0 ? parsed : 200_000;
    JsonlRotationScenario.Run(writes);
    return 0;
}

if (args.Length > 0 && args[0] == "jsonl-start")
{
    int constructions = args.Length > 1 && int.TryParse(args[1], out int parsed) && parsed > 0 ? parsed : 50;
    JsonlStartScenario.Run(constructions);
    return 0;
}

if (args.Length > 1 && args[0] == "read-path")
{
    return await EccentricWare.Web3.Auditing.Benchmarks.ReadPath.ReadPathProgram.RunAsync(args[1], args[2..]);
}

if (args.Length > 2 && args[0] == "spike")
{
    return await EccentricWare.Web3.Auditing.Benchmarks.Spikes.SpikeProgram.RunAsync(args[1], args[2]);
}

BenchmarkSwitcher.FromAssembly(typeof(AppendBenchmarks).Assembly).Run(args);
return 0;
