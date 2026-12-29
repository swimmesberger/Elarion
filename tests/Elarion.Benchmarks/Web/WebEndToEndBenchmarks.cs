using BenchmarkDotNet.Attributes;

namespace Elarion.Benchmarks.Web;

/// <summary>
/// One request at a time, end to end: client → Kestrel on loopback → authentication → the application → SQLite in
/// memory → JSON back. Three arms on the same infrastructure (<see cref="WebArm"/>): ASP.NET Core with no application,
/// the operations written by hand for speed, and the idiomatic Elarion application. The client runs in the same process,
/// so its time and allocations are in every arm; the <see cref="WebArm.AspNetCore"/> arm shows that floor, and the
/// difference between <see cref="WebArm.HandWritten"/> and <see cref="WebArm.Elarion"/> is what the framework costs over
/// hand-written code. Throughput under concurrency is the load runner's (<see cref="WebLoadRunner"/>).
/// <code>
///   dotnet run --project tests/Elarion.Benchmarks -c Release -- --filter "*WebEndToEnd*"
///   ELARION_BENCH_WEB_TELEMETRY=off …   to run without OpenTelemetry recording
/// </code>
/// </summary>
[MemoryDiagnoser]
public class WebEndToEndBenchmarks {
    private WebHarness _harness = null!;
    private WebCaller _caller = null!;

    [Params(WebArm.AspNetCore, WebArm.HandWritten, WebArm.Elarion)]
    public WebArm Arm { get; set; }

    [GlobalSetup]
    public void Setup() {
        _harness = WebHarness.StartAsync(Arm, WebLoadRunner.TelemetryFromEnvironment()).GetAwaiter().GetResult();
        _caller = _harness.NewCallerAsync().GetAwaiter().GetResult();
    }

    [GlobalCleanup]
    public void Cleanup() => _harness.DisposeAsync().AsTask().GetAwaiter().GetResult();

    [Benchmark]
    public async Task Create() => await _harness.CreateAsync();

    [Benchmark]
    public async Task Get() => await _harness.GetAsync(_caller);

    [Benchmark]
    public async Task Update() => await _harness.UpdateAsync(_caller);

    [Benchmark]
    public async Task List() => await _harness.ListAsync();

    /// <summary>A get whose answer is kept in memory.</summary>
    [Benchmark]
    public async Task GetCached() => await _harness.GetCachedAsync(_caller);

    /// <summary>What <see cref="Update"/> does, on a table whose get is cached, so that the commit evicts.</summary>
    [Benchmark]
    public async Task UpdateCached() => await _harness.UpdateCachedAsync(_caller);

    /// <summary>Two requests: a create, then the delete of the created row.</summary>
    [Benchmark]
    public async Task CreateDelete() => await _harness.CreateDeleteAsync();
}
