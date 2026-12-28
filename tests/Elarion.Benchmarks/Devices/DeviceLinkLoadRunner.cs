using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Dispatch;
using Elarion.Devices;
using Elarion.Devices.AspNetCore;
using Elarion.Devices.Client;
using Elarion.Migrations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Elarion.Benchmarks.Devices;

// SC-003 of spec 0121: one node on Kestrel that holds the links of 5,000 devices, each an Elarion.Devices.Client, on one
// PostgreSQL (Testcontainers, requires a Docker-compatible runtime). The node, the devices and this process, which plays the
// other node an operator's commands come from, are three processes on one machine, so the network costs nothing. Measured are
// the node's memory per link, the statements the database runs while nothing happens, the time from sending a command until
// the device has it, and the time until all devices are back after the node was restarted. A second node without links then asks a
// thousand of the devices by client calls, and so does the node that holds them (SC-002 and SC-003 of spec 0133). Not
// BenchmarkDotNet: each figure is taken once over real time.
//
//   dotnet run --project tests/Elarion.Benchmarks -c Release -- device-links [--devices 5000] [--rest 300] [--spread 30]
internal static class DeviceLinkLoadRunner {
    private const string Kind = "bench.meter";
    private const int Calls = 1000;
    private const int CallsAtOnce = 100;

    public static Task<int> RunAsync(string[] args) {
        return args switch {
            ["node", var port, var spread] => NodeAsync(int.Parse(port, CultureInfo.InvariantCulture), int.Parse(spread, CultureInfo.InvariantCulture)),
            ["fleet", var port] => FleetAsync(new Uri($"http://127.0.0.1:{port}/device")),
            _ => MeasureAsync(Option(args, "--devices", 5000), Option(args, "--rest", 300), Option(args, "--spread", 30))
        };
    }

    private static async Task<int> MeasureAsync(int devices, int restSeconds, int spread) {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        await using var container = new PostgreSqlBuilder("postgres:17-alpine")
            .WithCommand("-c", "shared_preload_libraries=pg_stat_statements").Build();
        await container.StartAsync();
        var database = container.GetConnectionString();
        await using var services = Services(new ServiceCollection().AddLogging(), database).BuildServiceProvider();
        await services.GetRequiredService<IMigrationRunner>().MigrateAsync();
        await ExecuteAsync(database, "CREATE EXTENSION pg_stat_statements");

        var credentials = new ConcurrentBag<string>();
        await EachAsync(Enumerable.Range(0, devices), services, async (_, provider) => {
            var registry = provider.GetRequiredService<IDevices>();
            var device = (await registry.CreateAsync(new DeviceCreateOptions { Kind = Kind, Name = "Meter" })).Value;
            var code = (await registry.IssueCodeAsync(device.Id)).Value;
            var paired = (await registry.PairAsync(new DevicePairingRequest { Code = code.Code })).Value;
            credentials.Add($"{device.Id} {paired.Token}");
        });

        var port = FreePort();
        using var web = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        using var node = new Child(["node", $"{port}", $"{spread}"], database);
        await node.WaitForAsync("ready", TimeSpan.FromMinutes(1));
        var empty = await MemoryAsync(web);

        using var fleet = new Child(["fleet", $"{port}"], database);
        foreach (var credential in credentials) fleet.Tell(credential);
        fleet.Tell("");
        await fleet.WaitForAsync($"linked {devices}", TimeSpan.FromMinutes(5));
        await Task.Delay(TimeSpan.FromSeconds(5));
        var full = await MemoryAsync(web);

        await ExecuteAsync(database, "SELECT pg_stat_statements_reset()");
        await Task.Delay(TimeSpan.FromSeconds(restSeconds));
        var statements = await StatementsAsync(database);

        var asked = string.Join('\n', credentials.Select(static credential => credential.Split(' ')[0]).Take(Calls));
        await ExecuteAsync(database, "SELECT pg_stat_statements_reset()");
        Console.WriteLine("Statements of the calls on the node with the links:");
        var here = await AskAsync(web, asked, 1);
        await StatementsAsync(database);
        var hereAtOnce = await AskAsync(web, asked, CallsAtOnce);
        double[] there, thereAtOnce;
        var otherPort = FreePort();
        using (var other = new Child(["node", $"{otherPort}", $"{spread}"], database))
        using (var otherWeb = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{otherPort}") }) {
            await other.WaitForAsync("ready", TimeSpan.FromMinutes(1));
            await ExecuteAsync(database, "SELECT pg_stat_statements_reset()");
            Console.WriteLine("Statements of the calls on another node:");
            there = await AskAsync(otherWeb, asked, 1);
            await StatementsAsync(database);
            thereAtOnce = await AskAsync(otherWeb, asked, CallsAtOnce);
            await other.StopAsync();
        }

        await ExecuteAsync(database, "SELECT pg_stat_statements_reset()");
        Console.WriteLine("Statements of the commands, and of the reads that wait for their results:");
        var commands = new ConcurrentBag<Guid>();
        var sending = Stopwatch.StartNew();
        await EachAsync(credentials, services, async (credential, provider) => commands.Add(
            (await provider.GetRequiredService<IDeviceCommands>().SendAsync(credential.Split(' ')[0],
                new ReadMeter { SentAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() })).Value));
        var sent = sending.Elapsed;
        var delays = new ConcurrentBag<double>();
        await EachAsync(commands, services, async (id, provider) => {
            var reader = provider.GetRequiredService<IDeviceCommands>();
            for (var tries = 0; tries < 600; tries++) {
                if (await reader.GetResultAsync<MeterRead>(id) is { IsSuccess: true } read) {
                    delays.Add(read.Value.Milliseconds);
                    return;
                }

                await Task.Delay(100);
            }
        });

        await StatementsAsync(database);

        var stopping = Stopwatch.StartNew();
        await node.StopAsync();
        var stopped = stopping.Elapsed;
        await fleet.WaitForAsync("linked 0", TimeSpan.FromSeconds(30));
        using var next = new Child(["node", $"{port}", $"{spread}"], database);
        await next.WaitForAsync("ready", TimeSpan.FromMinutes(1));
        var back = Stopwatch.StartNew();
        await fleet.WaitForAsync($"linked {devices}", TimeSpan.FromMinutes(10));
        var returned = back.Elapsed;

        var sorted = delays.Order().ToArray();
        Console.WriteLine($"{devices} linked devices, one node, a spread of {spread} s:");
        Console.WriteLine();
        Console.WriteLine("| What | Measured |");
        Console.WriteLine("|---|---|");
        Console.WriteLine($"| Managed memory per link | {(full.Heap - empty.Heap) / 1024.0 / devices:0.0} KB |");
        Console.WriteLine($"| The node's working set, without links and with them | {empty.WorkingSet >> 20} MB, {full.WorkingSet >> 20} MB |");
        Console.WriteLine($"| Statements per second at rest, over {restSeconds} s | {statements / (double)restSeconds:0.0} |");
        Console.WriteLine($"| Sending a command to each, 16 at a time | {sent.TotalSeconds:0.0} s |");
        Console.WriteLine($"| From sending a command until the device has it: p50, p99, longest | {Percentile(sorted, 0.5):0} ms, "
                          + $"{Percentile(sorted, 0.99):0} ms, {sorted[^1]:0} ms ({sorted.Length} of {devices} answered) |");
        foreach (var (what, times) in new[] {
                     ("A call from the node with the link, one at a time", here),
                     ("A call from another node, one at a time", there),
                     ($"A call from the node with the link, {CallsAtOnce} at a time", hereAtOnce),
                     ($"A call from another node, {CallsAtOnce} at a time", thereAtOnce)
                 })
            Console.WriteLine($"| {what}: p50, p99, longest | {Percentile(times, 0.5):0.0} ms, {Percentile(times, 0.99):0.0} ms, "
                              + $"{times[^1]:0.0} ms ({times.Length} answered) |");
        Console.WriteLine($"| Stopping the node | {stopped.TotalMilliseconds:0} ms |");
        Console.WriteLine($"| From the node's start until all devices are back | {returned.TotalSeconds:0} s |");
        return sorted.Length == devices && returned < TimeSpan.FromMinutes(2) ? 0 : 1;
    }

    private static async Task<int> NodeAsync(int port, int spread) {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, port));
        Services(builder.Services, Environment.GetEnvironmentVariable("ELARION_BENCH_DATABASE")!);
        builder.Services.AddAuthentication(DeviceAuthenticationDefaults.AuthenticationScheme).AddElarionDevices();
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton(new OperationDispatcher().Freeze()); // no operation of an application
        var app = builder.Build();
        app.UseWebSockets();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapElarionDeviceProtocol("/device", options => options.ReconnectSpread = TimeSpan.FromSeconds(spread));
        app.MapGet("/memory", (HttpContext context) => {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            var heap = GC.GetTotalMemory(true);
            return context.Response.WriteAsync($"{heap} {Environment.WorkingSet}");
        });
        // Asks the devices of the body, so many at a time, and answers how many milliseconds each call took.
        app.MapPost("/calls/{atOnce}", async (HttpContext context) => {
            var ids = (await new StreamReader(context.Request.Body).ReadToEndAsync()).Split('\n');
            var atOnce = int.Parse((string)context.Request.RouteValues["atOnce"]!, CultureInfo.InvariantCulture);
            var times = new ConcurrentBag<double>();
            await Parallel.ForEachAsync(ids, new ParallelOptions { MaxDegreeOfParallelism = atOnce }, async (id, ct) => {
                await using var scope = app.Services.CreateAsyncScope();
                var started = Stopwatch.GetTimestamp();
                var answer = await scope.ServiceProvider.GetRequiredService<IDeviceCalls>().CallAsync(id, new AskMeter(), cancellationToken: ct);
                if (answer.IsSuccess) times.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                else Console.WriteLine(answer.Error.Code);
            });
            await context.Response.WriteAsync(string.Join('\n', times.Select(static took => took.ToString(CultureInfo.InvariantCulture))));
        });
        app.Lifetime.ApplicationStarted.Register(static () => Console.WriteLine("ready"));
        await app.RunAsync();
        return 0;
    }

    private static async Task<int> FleetAsync(Uri address) {
        var clients = new List<DeviceClient>();
        while (await Console.In.ReadLineAsync() is { Length: > 0 } line) {
            var memory = new Remembered(new DeviceClientState { DeviceId = line.Split(' ')[0], Token = line.Split(' ')[1] });
            clients.Add(new DeviceClient(new DeviceClientOptions { Address = address, Memory = memory }
                .OnCommand("read", DeviceBenchmarkJsonContext.Default.ReadMeter, DeviceBenchmarkJsonContext.Default.MeterRead,
                    static (read, _) => ValueTask.FromResult(new MeterRead {
                        Milliseconds = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - read.SentAt
                    }))
                .OnCall("bench.read", DeviceBenchmarkJsonContext.Default.AskMeter, DeviceBenchmarkJsonContext.Default.MeterRead,
                    static (_, _) => ValueTask.FromResult(new MeterRead { Milliseconds = 0 }))));
        }

        // As after a power cut that ended: all of them start within the first ten seconds.
        foreach (var client in clients)
            _ = Task.Run(async () => {
                await Task.Delay(Random.Shared.Next(10_000));
                await client.RunAsync(CancellationToken.None);
            });
        for (var last = -1;;) {
            var linked = clients.Count(static client => client.IsLinked);
            if (linked != last) Console.WriteLine($"linked {last = linked}");
            await Task.Delay(50);
        }
    }

    private static IServiceCollection Services(IServiceCollection services, string database) {
        services.AddElarionPostgreSql(new NpgsqlConnectionStringBuilder(database) { MaxPoolSize = 40 }.ConnectionString);
        services.AddElarionMigrations(static options => options.ApplyOnStartup = false);
        services.AddElarionPostgreSqlDevices();
        services.AddSingleton(new DeviceKindDescriptor { Name = Kind, Type = typeof(MeterRead), StatusType = typeof(MeterRead) });
        services.AddSingleton(new DeviceCommandDescriptor {
            Name = "read", Kind = Kind, Type = typeof(ReadMeter), Expires = TimeSpan.FromMinutes(5), RunsFor = TimeSpan.FromMinutes(1)
        });
        services.AddSingleton<ClientCallDescriptor>(new ClientCallDescriptor<AskMeter, MeterRead> {
            Name = "bench.read", Timeout = TimeSpan.FromSeconds(10)
        });
        return services.ConfigureElarionJson(static options =>
            options.TypeInfoResolvers.Add(DeviceBenchmarkJsonContext.Default));
    }

    private static Task EachAsync<T>(IEnumerable<T> items, IServiceProvider services, Func<T, IServiceProvider, Task> run) {
        return Parallel.ForEachAsync(items, new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (item, _) => {
            await using var scope = services.CreateAsyncScope();
            await run(item, scope.ServiceProvider);
        });
    }

    private static async Task<double[]> AskAsync(HttpClient web, string ids, int atOnce) {
        using var response = await web.PostAsync($"/calls/{atOnce}", new StringContent(ids));
        var lines = (await response.EnsureSuccessStatusCode().Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return [.. lines.Select(static line => double.Parse(line, CultureInfo.InvariantCulture)).Order()];
    }

    private static async Task<(long Heap, long WorkingSet)> MemoryAsync(HttpClient web) {
        var parts = (await web.GetStringAsync("/memory")).Split(' ');
        return (long.Parse(parts[0], CultureInfo.InvariantCulture), long.Parse(parts[1], CultureInfo.InvariantCulture));
    }

    private static async Task ExecuteAsync(string database, string sql) {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    // Of the nodes: what this process reads and the pool's own commands do not count.
    private static async Task<long> StatementsAsync(string database) {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT query, calls FROM pg_stat_statements
            WHERE query ~ '^(SELECT|INSERT|UPDATE|DELETE|WITH)' AND query NOT LIKE '%pg_advisory_unlock_all%'
                AND query NOT LIKE '%pg_stat_statements%'
            ORDER BY calls DESC
            """, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var sum = 0L;
        while (await reader.ReadAsync()) {
            sum += reader.GetInt64(1);
            var text = reader.GetString(0).ReplaceLineEndings(" ");
            Console.WriteLine($"  {reader.GetInt64(1),7} {text[..Math.Min(110, text.Length)]}");
        }

        return sum;
    }

    private static int FreePort() {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static double Percentile(double[] sorted, double fraction) {
        return sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(fraction * sorted.Length) - 1)];
    }

    private static int Option(string[] args, string name, int fallback) {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? int.Parse(args[index + 1], CultureInfo.InvariantCulture) : fallback;
    }

    private sealed class Remembered(DeviceClientState state) : IDeviceClientMemory {
        private DeviceClientState _state = state;

        public ValueTask<DeviceClientState> LoadAsync(CancellationToken cancellationToken) {
            return ValueTask.FromResult(_state);
        }

        public ValueTask SaveAsync(DeviceClientState state, CancellationToken cancellationToken) {
            _state = state;
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>This program in another role; it says what happens on its output.</summary>
    private sealed class Child : IDisposable {
        private readonly Process _process;
        private volatile string _last = "";

        public Child(string[] role, string database) {
            var start = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardInput = true, RedirectStandardOutput = true };
            // Started by `dotnet run` this is the program itself, by `dotnet <dll>` it is the runtime.
            if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet")
                start.ArgumentList.Add(typeof(DeviceLinkLoadRunner).Assembly.Location);
            start.ArgumentList.Add("device-links");
            foreach (var part in role) start.ArgumentList.Add(part);
            start.Environment["ELARION_BENCH_DATABASE"] = database;
            _process = Process.Start(start)!;
            _process.OutputDataReceived += (_, line) => {
                if (line.Data is null) return;
                if (line.Data == "ready" || line.Data.StartsWith("linked ", StringComparison.Ordinal)) _last = line.Data;
                else Console.WriteLine($"[{role[0]}] {line.Data}");
            };
            _process.BeginOutputReadLine();
        }

        public void Dispose() {
            if (!_process.HasExited) _process.Kill();
            _process.Dispose();
        }

        public void Tell(string line) {
            _process.StandardInput.WriteLine(line);
        }

        public async Task WaitForAsync(string line, TimeSpan limit) {
            var waited = Stopwatch.StartNew();
            while (_last != line) {
                if (_process.HasExited || waited.Elapsed > limit)
                    throw new InvalidOperationException($"Waited for '{line}'; the last was '{_last}'.");
                await Task.Delay(20);
            }
        }

        // As an orchestrator stops a node: SIGTERM, and the host's own shutdown.
        public async Task StopAsync() {
            using var kill = Process.Start("kill", ["-TERM", _process.Id.ToString(CultureInfo.InvariantCulture)]);
            await _process.WaitForExitAsync();
        }
    }
}

/// <summary>The command of the measurement.</summary>
internal sealed record ReadMeter : IDeviceCommand {
    public required long SentAt { get; init; }
}

/// <summary>The client call of the measurement.</summary>
internal sealed record AskMeter : IClientCall<MeterRead>;

/// <summary>How long it took to the device.</summary>
internal sealed record MeterRead {
    public required long Milliseconds { get; init; }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(ReadMeter))]
[JsonSerializable(typeof(MeterRead))]
[JsonSerializable(typeof(AskMeter))]
internal sealed partial class DeviceBenchmarkJsonContext : JsonSerializerContext;
