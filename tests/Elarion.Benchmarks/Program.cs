using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Diagnostics.dotTrace;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;

// Run all benchmarks:
//   dotnet run --project tests/Elarion.Benchmarks -c Release
// Run a subset / quick smoke:
//   dotnet run --project tests/Elarion.Benchmarks -c Release -- --filter "*ActorCall*"
//   dotnet run --project tests/Elarion.Benchmarks -c Release -- --filter "*" --job short
//
// Profiling (opt-in, cross-platform / macOS — always pair with a tight --filter so the profiled run stays small):
//
//   Flamegraph (speedscope) via EventPipeProfiler — built into BenchmarkDotNet, nothing extra to attach:
//     dotnet run --project tests/Elarion.Benchmarks -c Release -- --filter "*Ask*" --profiler EP
//     # writes a .nettrace under BenchmarkDotNet.Artifacts/; convert it to a flamegraph:
//     #   dotnet tool install -g dotnet-trace                                  (once)
//     #   dotnet-trace convert <file>.nettrace --format speedscope             → open the .json on https://speedscope.app
//
//   dotTrace snapshot — DotTraceDiagnoser, opt-in via the env var below (auto-downloads the JetBrains CLI on first run):
//     ELARION_BENCH_DOTTRACE=1 dotnet run --project tests/Elarion.Benchmarks -c Release -- --filter "*Ask*"
//     # writes a .dtt snapshot under BenchmarkDotNet.Artifacts/ — open it in JetBrains dotTrace / Rider.
//
//   Runtime async A/B (.NET 11) — runs every selected benchmark twice on net11.0: once as the repository builds by
//   default (runtime async, the baseline) and once rebuilt with compiler-generated state machines
//   (/p:ElarionRuntimeAsync=false, which flows to every referenced Elarion project; see Directory.Build.targets, ADR-0092):
//     ELARION_BENCH_RUNTIME_ASYNC=compare dotnet run --project tests/Elarion.Benchmarks -c Release -f net11.0 -- --filter "*HandlerPipeline*"
//     # compare-short is a quicker pass (1 launch, 3 warmup and 10 measured iterations) for wide filters.
//
// End-to-end web throughput (not BenchmarkDotNet): three arms on Kestrel under concurrent load; see Web/WebLoadRunner.cs.
//   dotnet run --project tests/Elarion.Benchmarks -c Release -- web-load
//
// Load of the job store with its real worker (not BenchmarkDotNet): a backlog drained by 1, 3 and 10
// nodes on one PostgreSQL, and the delay from enqueue to start; see Jobs/JobsLoadRunner.cs.
//   dotnet run --project tests/Elarion.Benchmarks -c Release -- jobs-load
if (args is ["web-load", .. var loadArgs])
    return await Elarion.Benchmarks.Web.WebLoadRunner.RunAsync(loadArgs);
// SC-002 of spec 0073, the delay from an enqueue's commit to the job's start on another node: see Jobs/JobWakeUpLatencyRunner.cs.
if (args is ["jobs-wake-up", .. var wakeUpArgs]) return await Elarion.Benchmarks.Jobs.JobWakeUpLatencyRunner.RunAsync(wakeUpArgs);

// The queue beside the jobs on it, and after crashes (ADR-0275): queue-run load, queue-run crash; see
// Queues/QueueLoadRunner.cs.
if (args is ["queue-run", .. var queueArgs]) return await Elarion.Benchmarks.Queues.QueueLoadRunner.RunAsync(queueArgs);

// The journal after crashes, idle, and its rate and latency: journal-run crash | idle | load; see
// Journals/JournalLoadRunner.cs.
if (args is ["journal-run", .. var journalArgs]) return await Elarion.Benchmarks.Journals.JournalLoadRunner.RunAsync(journalArgs);

if (args is ["jobs-load", .. var jobsLoadArgs])
    return await Elarion.Benchmarks.Jobs.JobsLoadRunner.RunAsync(jobsLoadArgs);

// SC-003 of spec 0121, the links of 5,000 devices on one node, their commands and their return: see Devices/DeviceLinkLoadRunner.cs.
//   dotnet run --project tests/Elarion.Benchmarks -c Release -- device-links
if (args is ["device-links", .. var linkArgs])
    return await Elarion.Benchmarks.Devices.DeviceLinkLoadRunner.RunAsync(linkArgs);

// Large blobs through the PostgreSQL blob store (not BenchmarkDotNet): throughput and the database backend's peak memory
// for a save and a read, a staged upload, a range read; needs a local server, see Blobs/BlobStoreLoadRunner.cs.
//   dotnet run --project tests/Elarion.Benchmarks -c Release -- blob-store "<connection string>" --part memory
if (args is ["blob-store", .. var blobArgs])
    return await Elarion.Benchmarks.Blobs.BlobStoreLoadRunner.RunAsync(blobArgs);

IConfig config = DefaultConfig.Instance;
if (Environment.GetEnvironmentVariable("ELARION_BENCH_DOTTRACE") is "1" or "true")
    config = config.AddDiagnoser(new DotTraceDiagnoser());

if (Environment.GetEnvironmentVariable("ELARION_BENCH_RUNTIME_ASYNC") is { } runtimeAsyncMode
    && runtimeAsyncMode.StartsWith("compare", StringComparison.Ordinal)) {
    var job = runtimeAsyncMode == "compare-short"
        ? Job.Default.WithLaunchCount(1).WithWarmupCount(3).WithIterationCount(10)
        : Job.Default;
    config = config
        .AddJob(job.WithId("RuntimeAsync").AsBaseline())
        .AddJob(job.WithArguments([new MsBuildArgument("/p:ElarionRuntimeAsync=false")]).WithId("StateMachines"));
}

BenchmarkSwitcher.FromAssembly(typeof(Elarion.Benchmarks.Actors.ActorCallBenchmarks).Assembly).Run(args, config);
return 0;
