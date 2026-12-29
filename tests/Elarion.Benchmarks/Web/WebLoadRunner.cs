using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Elarion.Benchmarks.Web;

/// <summary>
/// Throughput of the end-to-end web benchmark's arms under concurrency: for each arm and operation, a number of callers
/// send requests back to back for a fixed time, and the runner reports operations per second, latency percentiles,
/// allocated bytes and CPU time per operation, and the garbage collections.
/// <para>
/// The client runs in the same process: its CPU time and allocations are in every number, and it competes with the
/// server for the cores. The <see cref="WebArm.AspNetCore"/> arm measures that floor. For a server-only number, run
/// <c>tests/Elarion.Benchmarks.WebApp</c> on its own and load it with an external generator (see its Program.cs).
/// </para>
/// <code>
///   dotnet run --project tests/Elarion.Benchmarks -c Release -- web-load
///   dotnet run --project tests/Elarion.Benchmarks -c Release -- web-load --arms Elarion --ops Get,List --seconds 20
///       --concurrency 64 --warmup 5 --telemetry off
///   … -- web-load --postgres   the Elarion arm on PostgreSQL, as one node and with Elarion:SeveralNodes, whose commits carry
///                              what the other nodes have to hear. In a container, or on the server ELARION_BENCH_POSTGRES names.
/// </code>
/// </summary>
public static class WebLoadRunner {
    private const int MaxMicroseconds = 200_000;

    public static bool TelemetryFromEnvironment() =>
        Environment.GetEnvironmentVariable("ELARION_BENCH_WEB_TELEMETRY") is not ("off" or "0" or "false");

    public static async Task<int> RunAsync(string[] args) {
        var arms = Option(args, "--arms", "AspNetCore,HandWritten,Elarion").Split(',').Select(Enum.Parse<WebArm>).ToArray();
        var operations = Option(args, "--ops", "Create,Get,GetCached,Update,UpdateCached,List,CreateDelete").Split(',')
            .Select(Enum.Parse<WebOperation>).ToArray();
        var seconds = int.Parse(Option(args, "--seconds", "10"), CultureInfo.InvariantCulture);
        var warmup = int.Parse(Option(args, "--warmup", "3"), CultureInfo.InvariantCulture);
        var concurrency = int.Parse(Option(args, "--concurrency", "32"), CultureInfo.InvariantCulture);
        var telemetry = Option(args, "--telemetry", TelemetryFromEnvironment() ? "on" : "off") != "off";

        Console.WriteLine($"web-load: {Environment.ProcessorCount} cores, server GC {System.Runtime.GCSettings.IsServerGC}, "
                          + $"{concurrency} callers, {warmup} s warm-up + {seconds} s per operation, telemetry {(telemetry ? "on" : "off")}");
        var results = new List<Measurement>();
        await using var postgres = args.Contains("--postgres") ? await WebPostgres.StartAsync() : null;
        (string Name, WebArm Arm, bool SeveralNodes)[] hosts = postgres is null
            ? [.. arms.Select(static arm => (arm.ToString(), arm, false))]
            : [("OneNode", WebArm.Elarion, false), ("SeveralNodes", WebArm.Elarion, true)];
        foreach (var (name, arm, severalNodes) in hosts) {
            var database = postgres is null ? null : await postgres.CreateDatabaseAsync();
            await using var harness = await WebHarness.StartAsync(arm, telemetry, connections: concurrency, postgres: database,
                severalNodes: severalNodes);
            var callers = new WebCaller[concurrency];
            for (var i = 0; i < callers.Length; i++) callers[i] = await harness.NewCallerAsync();

            foreach (var operation in operations) {
                await MeasureAsync(harness, operation, callers, TimeSpan.FromSeconds(warmup));
                var result = await MeasureAsync(harness, operation, callers, TimeSpan.FromSeconds(seconds)) with { Host = name };
                results.Add(result);
                Console.WriteLine(result.ToRow());
            }
        }

        Console.WriteLine();
        Console.WriteLine(Table(results));
        return 0;
    }

    private static async Task<Measurement> MeasureAsync(
        WebHarness harness, WebOperation operation, WebCaller[] callers, TimeSpan duration) {
        var histogram = new long[MaxMicroseconds + 1];
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var gen0 = GC.CollectionCount(0);
        var gen1 = GC.CollectionCount(1);
        var gen2 = GC.CollectionCount(2);
        var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        var allocated = GC.GetTotalAllocatedBytes(precise: true);
        var started = Stopwatch.GetTimestamp();
        var deadline = started + (long)(duration.TotalSeconds * Stopwatch.Frequency);

        var workers = callers.Select(caller => Task.Run(async () => {
            long count = 0;
            while (Stopwatch.GetTimestamp() < deadline) {
                var before = Stopwatch.GetTimestamp();
                await harness.RunAsync(operation, caller);
                var micros = (long)Stopwatch.GetElapsedTime(before).TotalMicroseconds;
                Interlocked.Increment(ref histogram[Math.Min(micros, MaxMicroseconds)]);
                count++;
            }

            return count;
        })).ToArray();
        var counts = await Task.WhenAll(workers);

        var elapsed = Stopwatch.GetElapsedTime(started);
        var operations = counts.Sum();
        process.Refresh();
        return new Measurement(
            harness.Arm.ToString(), operation, operations, elapsed,
            AllocatedPerOperation: (GC.GetTotalAllocatedBytes(precise: true) - allocated) / (double)operations,
            CpuMicrosecondsPerOperation: (process.TotalProcessorTime - cpu).TotalMicroseconds / operations,
            P50: Percentile(histogram, operations, 0.50),
            P90: Percentile(histogram, operations, 0.90),
            P99: Percentile(histogram, operations, 0.99),
            Gen0: GC.CollectionCount(0) - gen0,
            Gen1: GC.CollectionCount(1) - gen1,
            Gen2: GC.CollectionCount(2) - gen2);
    }

    private static long Percentile(long[] histogram, long total, double percentile) {
        var target = (long)Math.Ceiling(total * percentile);
        long seen = 0;
        for (var micros = 0; micros < histogram.Length; micros++) {
            seen += histogram[micros];
            if (seen >= target) return micros;
        }

        return MaxMicroseconds;
    }

    private static string Option(string[] args, string name, string fallback) {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : fallback;
    }

    private static string Table(List<Measurement> results) {
        var floor = results.Where(static r => r.Host == nameof(WebArm.AspNetCore)).ToDictionary(static r => r.Operation);
        var text = new StringBuilder();
        text.AppendLine("| Arm | Operation | Ops/s | p50 µs | p90 µs | p99 µs | Alloc/op | Alloc/op over floor | CPU µs/op | Gen0/1/2 |");
        text.AppendLine("| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |");
        foreach (var r in results) {
            var over = floor.TryGetValue(r.Operation, out var f) && r != f
                ? Bytes(r.AllocatedPerOperation - f.AllocatedPerOperation)
                : "";
            text.AppendLine(CultureInfo.InvariantCulture,
                $"| {r.Host} | {r.Operation} | {r.OperationsPerSecond:N0} | {r.P50} | {r.P90} | {r.P99} | "
                + $"{Bytes(r.AllocatedPerOperation)} | {over} | {r.CpuMicrosecondsPerOperation:N1} | {r.Gen0}/{r.Gen1}/{r.Gen2} |");
        }

        return text.ToString();
    }

    private static string Bytes(double bytes) => Math.Abs(bytes) >= 1024
        ? (bytes / 1024).ToString("N1", CultureInfo.InvariantCulture) + " KB"
        : bytes.ToString("N0", CultureInfo.InvariantCulture) + " B";

    private sealed record Measurement(
        string Host, WebOperation Operation, long Operations, TimeSpan Elapsed, double AllocatedPerOperation,
        double CpuMicrosecondsPerOperation, long P50, long P90, long P99, int Gen0, int Gen1, int Gen2) {
        public double OperationsPerSecond => Operations / Elapsed.TotalSeconds;

        public string ToRow() => string.Create(CultureInfo.InvariantCulture,
            $"{Host,-12} {Operation,-13} {OperationsPerSecond,10:N0} ops/s  p50 {P50} µs  p99 {P99} µs  "
            + $"{AllocatedPerOperation,10:N0} B/op  {CpuMicrosecondsPerOperation,8:N1} µs CPU/op");
    }
}
