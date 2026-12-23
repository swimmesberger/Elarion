using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Elarion.Abstractions.Pipeline;
using Elarion.Blobs;
using Elarion.Blobs.PostgreSql;
using Elarion.Migrations;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Elarion.Benchmarks.Blobs;

/// <summary>
/// The PostgreSQL blob store's content rows (ADR-0254) under large blobs, through the store as an application uses it:
/// save and read throughput, the peak memory of the database server process that serves one save or read (also of a
/// blob a release before kept in one value), a staged
/// upload's appends and completion, a copy and a move beside the ways an application had before them (ADR-0258), and a
/// range read. Not BenchmarkDotNet: one pass over sizes too large to repeat.
/// <para>
/// It needs a PostgreSQL server on this machine, because the memory figures sample the resident set size of the
/// server's backend processes with <c>ps</c>, and an empty database it may create tables in. On macOS the resident set
/// includes the shared buffers a backend touched, so measure memory against a server started with a small
/// <c>shared_buffers</c> (16 MB), and throughput against one with a realistic setting. Content is pseudo-random, as
/// incompressible as uploaded files mostly are; every save hashes it, and every read hashes it again, as a registry
/// verifying a digest does.
/// </para>
/// <code>
///   dotnet run --project tests/Elarion.Benchmarks -c Release -- blob-store "Host=127.0.0.1;Port=55433;Username=bench;Database=blobs" \
///       --part memory --sizes 16,256,768
///   dotnet run --project tests/Elarion.Benchmarks -c Release -- blob-store "&lt;connection string&gt;" --part throughput \
///       --sizes 16,256,768 --counts 8,2,1 --row-size 1048576
///   parts: memory, one-value, throughput, staged, copy, range, all
/// </code>
/// </summary>
public static class BlobStoreLoadRunner {
    private const long MiB = 1024 * 1024;

    // How long an operation the memory part samples keeps its connection open after its last byte: a 16 MiB read is over
    // within one ps sample, and the backend exits with the connection.
    private static readonly TimeSpan SampleHold = TimeSpan.FromMilliseconds(500);

    public static async Task<int> RunAsync(string[] args) {
        if (args.Length == 0 || args[0].StartsWith("--", StringComparison.Ordinal)) {
            Console.Error.WriteLine("blob-store: pass the connection string of an empty database first.");
            return 2;
        }

        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        var connectionString = args[0];
        var part = Option(args, "--part", "all");
        var sizes = Option(args, "--sizes", "16,256,768").Split(',').Select(long.Parse).ToArray();
        var counts = Option(args, "--counts", "8,2,1").Split(',').Select(int.Parse).ToArray();
        var rowSize = int.Parse(Option(args, "--row-size", PostgreSqlBlobStoreOptions.DefaultContentRowSize.ToString(
            CultureInfo.InvariantCulture)), CultureInfo.InvariantCulture);

        await using (var setup = BuildHost(connectionString, rowSize)) {
            await setup.GetRequiredService<IMigrationRunner>().MigrateAsync();
        }

        await CleanAsync(connectionString);

        Console.WriteLine($"blob-store: rows of {rowSize / 1024} KiB, server {await ScalarAsync<string>(connectionString,
            "SELECT current_setting('server_version') || ', shared_buffers ' || current_setting('shared_buffers')")}");
        if (part is "memory" or "all") await MemoryAsync(connectionString, rowSize, sizes);
        if (part is "one-value" or "all") await OneValueAsync(connectionString, rowSize);
        if (part is "throughput" or "all") await ThroughputAsync(connectionString, rowSize, sizes, counts);
        if (part is "staged" or "all") await StagedAsync(connectionString, rowSize, sizes);
        if (part is "copy" or "all") await CopyAsync(connectionString, rowSize, sizes);
        if (part is "range" or "all") await RangeAsync(connectionString, rowSize);
        return 0;
    }

    // One save, one streaming read and one read inside a transaction per size, each on fresh backends (no pooling), with
    // the peak resident set of the backends that served it.
    private static async Task MemoryAsync(string connectionString, int rowSize, long[] sizes) {
        var unpooled = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString;
        await using var host = BuildHost(unpooled, rowSize);
        var idle = await IdleBackendAsync(unpooled);
        Console.WriteLine();
        Console.WriteLine($"Peak backend memory (a fresh idle backend: {idle / MiB} MiB)");
        Console.WriteLine("| Size | Save | Streaming read | Read in a transaction |");
        Console.WriteLine("|---|---|---|---|");
        foreach (var size in sizes) {
            var blobRef = new BlobRef { Value = "" };
            var save = await PeakAsync(unpooled, async () => {
                await using var scope = host.CreateAsyncScope();
                blobRef = await scope.ServiceProvider.GetRequiredService<IBlobStore>()
                    .SaveAsync(Request($"memory-{size}"), new GeneratedStream(size * MiB, 1), CancellationToken.None);
                await Task.Delay(SampleHold);
            });
            var read = await PeakAsync(unpooled, async () => {
                await using var scope = host.CreateAsyncScope();
                await ReadAsync(scope.ServiceProvider.GetRequiredService<IBlobStore>(), blobRef, SampleHold);
            });
            var transactional = await PeakAsync(unpooled, async () => {
                await using var scope = host.CreateAsyncScope();
                await using var transaction = await scope.ServiceProvider.GetRequiredService<IUnitOfWork>()
                    .BeginAsync(UnitOfWorkOptions.Default, CancellationToken.None);
                await ReadAsync(scope.ServiceProvider.GetRequiredService<IBlobStore>(), blobRef, SampleHold);
            });
            Console.WriteLine($"| {size} MiB | {save / MiB} MiB | {read / MiB} MiB | {transactional / MiB} MiB |");
            await CleanAsync(unpooled);
        }
    }

    // The reads of a blob a release before ADR-0254 stored: its whole content in one row.
    private static async Task OneValueAsync(string connectionString, int rowSize) {
        const long size = 256;
        var unpooled = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString;
        await using var host = BuildHost(unpooled, rowSize);
        BlobRef blobRef;
        await using (var scope = host.CreateAsyncScope()) {
            blobRef = await scope.ServiceProvider.GetRequiredService<IBlobStore>()
                .SaveAsync(Request("one-value"), new GeneratedStream(size * MiB, 1), CancellationToken.None);
        }

        await using (var connection = new NpgsqlConnection(unpooled)) {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                """
                WITH cut AS (DELETE FROM blob_contents WHERE blob_id = $1 RETURNING byte_offset, content)
                INSERT INTO blob_contents (blob_id, byte_offset, content)
                SELECT $1, 0, string_agg(content, ''::bytea ORDER BY byte_offset) FROM cut
                """, connection) { CommandTimeout = 300 };
            command.Parameters.Add(new NpgsqlParameter { Value = blobRef.Value });
            await command.ExecuteNonQueryAsync();
        }

        var streaming = new Stopwatch();
        var read = await PeakAsync(unpooled, async () => {
            await using var scope = host.CreateAsyncScope();
            streaming.Start();
            await ReadAsync(scope.ServiceProvider.GetRequiredService<IBlobStore>(), blobRef);
            streaming.Stop();
        });
        var inTransaction = new Stopwatch();
        var transactional = await PeakAsync(unpooled, async () => {
            await using var scope = host.CreateAsyncScope();
            await using var transaction = await scope.ServiceProvider.GetRequiredService<IUnitOfWork>()
                .BeginAsync(UnitOfWorkOptions.Default, CancellationToken.None);
            inTransaction.Start();
            await ReadAsync(scope.ServiceProvider.GetRequiredService<IBlobStore>(), blobRef);
            inTransaction.Stop();
        });
        Console.WriteLine();
        Console.WriteLine($"A blob of {size} MiB kept in one value: peak backend memory and MB/s");
        Console.WriteLine($"| Streaming read | {read / MiB} MiB | {Rate(size * MiB, streaming.Elapsed)} |");
        Console.WriteLine($"| Read in a transaction | {transactional / MiB} MiB | {Rate(size * MiB, inTransaction.Elapsed)} |");
        await CleanAsync(unpooled);
    }

    private static async Task ThroughputAsync(string connectionString, int rowSize, long[] sizes, int[] counts) {
        await using var host = BuildHost(connectionString, rowSize);
        Console.WriteLine();
        Console.WriteLine("Throughput, pooled connections, MB/s (save / streaming read / read in a transaction)");
        Console.WriteLine("| Blobs | Save | Streaming read | Read in a transaction |");
        Console.WriteLine("|---|---|---|---|");
        for (var i = 0; i < sizes.Length; i++) {
            var size = sizes[i];
            var count = i < counts.Length ? counts[i] : 1;
            var refs = new List<BlobRef>();
            var save = Stopwatch.StartNew();
            for (var n = 0; n < count; n++) {
                await using var scope = host.CreateAsyncScope();
                refs.Add(await scope.ServiceProvider.GetRequiredService<IBlobStore>().SaveAsync(
                    Request($"throughput-{size}-{n}"), new GeneratedStream(size * MiB, n), CancellationToken.None));
            }

            save.Stop();
            var read = Stopwatch.StartNew();
            foreach (var blobRef in refs) {
                await using var scope = host.CreateAsyncScope();
                await ReadAsync(scope.ServiceProvider.GetRequiredService<IBlobStore>(), blobRef);
            }

            read.Stop();
            var transactional = Stopwatch.StartNew();
            foreach (var blobRef in refs) {
                await using var scope = host.CreateAsyncScope();
                await using var transaction = await scope.ServiceProvider.GetRequiredService<IUnitOfWork>()
                    .BeginAsync(UnitOfWorkOptions.Default, CancellationToken.None);
                await ReadAsync(scope.ServiceProvider.GetRequiredService<IBlobStore>(), blobRef);
            }

            transactional.Stop();
            var bytes = (double)size * MiB * count;
            Console.WriteLine($"| {size} MiB x {count} | {Rate(bytes, save.Elapsed)} | {Rate(bytes, read.Elapsed)} | " +
                              $"{Rate(bytes, transactional.Elapsed)} |");
            await CleanAsync(connectionString);
        }
    }

    // Uploads in 4 MiB appends, as a tus client sends them, then the completion that hands the rows to the blob. The
    // completion reads the bytes once to hash them, without sending them to the application.
    private static async Task StagedAsync(string connectionString, int rowSize, long[] sizes) {
        await using var host = BuildHost(connectionString, rowSize);
        const long chunk = 4 * MiB;
        Console.WriteLine();
        Console.WriteLine("Staged upload in appends of 4 MiB; the completion hands the rows over and hashes them");
        Console.WriteLine("| Size | Appends | WAL | Completion | WAL |");
        Console.WriteLine("|---|---|---|---|---|");
        foreach (var size in sizes) {
            var total = size * MiB;
            string uploadId;
            await using (var scope = host.CreateAsyncScope()) {
                uploadId = (await scope.ServiceProvider.GetRequiredService<IStagedUploadStore>().CreateAsync(
                    new StagedUploadCreation {
                        Container = "bench",
                        Name = $"staged-{Guid.CreateVersion7():N}",
                        Length = total,
                        ContentType = "application/octet-stream",
                        ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
                    },
                    CancellationToken.None)).Id;
            }

            var appends = await MeasureAsync(connectionString, async () => {
                for (long offset = 0; offset < total; offset += chunk) {
                    await using var scope = host.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<IStagedUploadStore>().AppendAsync(
                        uploadId, offset, new GeneratedStream(chunk, (int)(offset / chunk)), CancellationToken.None);
                }
            });
            var completion = await MeasureAsync(connectionString, async () => {
                await using var scope = host.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<IStagedUploadStore>().CompleteAsync(
                    uploadId,
                    new StagedUploadCompletion {
                        SessionExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
                        BlobExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
                    },
                    CancellationToken.None);
            });
            Console.WriteLine($"| {size} MiB | {appends.Seconds:F2} s | {appends.Wal / MiB} MiB | " +
                              $"{completion.Seconds:F2} s | {completion.Wal / 1024} KiB |");
            await CleanAsync(connectionString);
        }
    }

    // A copy and a move inside the store, beside the copy through the application (read one blob, save it as another) and
    // the copy plus delete a move replaces. The peak memory is that of the backend that serves the copy.
    private static async Task CopyAsync(string connectionString, int rowSize, long[] sizes) {
        var unpooled = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString;
        await using var host = BuildHost(unpooled, rowSize);
        Console.WriteLine();
        Console.WriteLine("Copy and move");
        Console.WriteLine("| Size | Through the application | Copy | WAL | Backend memory | Copy, then delete | Move | WAL |");
        Console.WriteLine("|---|---|---|---|---|---|---|---|");
        foreach (var size in sizes) {
            BlobRef source;
            await using (var scope = host.CreateAsyncScope()) {
                source = await scope.ServiceProvider.GetRequiredService<IBlobStore>().SaveAsync(
                    Request($"copy-{size}"), new GeneratedStream(size * MiB, 3), CancellationToken.None);
            }

            var through = await MeasureStoreAsync(async store => {
                await using var download = await store.OpenReadAsync(source, CancellationToken.None);
                await store.SaveAsync(Request("through"), download!.Content, CancellationToken.None);
            });
            (double Seconds, long Wal) copy = default;
            BlobRef? copied = null;
            var memory = await PeakAsync(unpooled, async () => copy = await MeasureStoreAsync(async store =>
                copied = await store.CopyAsync(source, Target("copied"), CancellationToken.None)));
            var copyAndDelete = await MeasureStoreAsync(async store => {
                await store.CopyAsync(source, Target("copied-then-deleted"), CancellationToken.None);
                await store.DeleteAsync(source, CancellationToken.None);
            });
            var move = await MeasureStoreAsync(store =>
                store.MoveAsync(copied!.Value, Target("moved"), CancellationToken.None));
            Console.WriteLine(
                $"| {size} MiB | {through.Seconds:F2} s | {copy.Seconds:F2} s | {copy.Wal / MiB} MiB | {memory / MiB} MiB | " +
                $"{copyAndDelete.Seconds:F2} s | {move.Seconds * 1000:F1} ms | {move.Wal / 1024} KiB |");
            await CleanAsync(unpooled);
        }

        async Task<(double Seconds, long Wal)> MeasureStoreAsync(Func<IBlobStore, Task> operation) {
            await using var scope = host.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IBlobStore>();
            return await MeasureAsync(unpooled, () => operation(store));
        }

        static BlobTarget Target(string name) {
            return new BlobTarget { Container = "bench", Name = name };
        }
    }

    private static async Task<(double Seconds, long Wal)> MeasureAsync(string connectionString, Func<Task> operation) {
        var before = await WalAsync(connectionString);
        var watch = Stopwatch.StartNew();
        await operation();
        watch.Stop();
        return (watch.Elapsed.TotalSeconds, await WalAsync(connectionString) - before);
    }

    // Parts of a 512 MiB blob on both read paths: a whole row, and small parts from the middle of one, where what the
    // server sends beside the part shows.
    private static async Task RangeAsync(string connectionString, int rowSize) {
        const int repeats = 51;
        await using var host = BuildHost(connectionString, rowSize);
        BlobRef blobRef;
        await using (var scope = host.CreateAsyncScope()) {
            blobRef = await scope.ServiceProvider.GetRequiredService<IBlobStore>()
                .SaveAsync(Request("range"), new GeneratedStream(512 * MiB, 7), CancellationToken.None);
        }

        // The times come from a direct connection, the bytes from one read of a second host behind the forwarder.
        await using var forwarder = new CountingForwarder(connectionString);
        await using var counted = BuildHost(forwarder.ConnectionString, rowSize);

        async Task<(double Milliseconds, long Received)> ReadPartAsync(
            ServiceProvider services, BlobReadOptions part, bool inTransaction) {
            await using var scope = services.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IBlobStore>();
            await using var transaction = inTransaction
                ? await scope.ServiceProvider.GetRequiredService<IUnitOfWork>()
                    .BeginAsync(UnitOfWorkOptions.Default, CancellationToken.None)
                : null;
            // The metadata read opens the session's connection first, so the timing covers the range alone.
            await store.GetMetadataAsync(blobRef, CancellationToken.None);
            var before = forwarder.Received;
            var watch = Stopwatch.StartNew();
            await using (var download = await store.OpenReadAsync(blobRef, part, CancellationToken.None)) {
                await download!.Content.CopyToAsync(Stream.Null);
            }

            return (watch.Elapsed.TotalMilliseconds, forwarder.Received - before);
        }

        async Task<string> MeasureAsync(BlobReadOptions part, bool inTransaction) {
            var times = new List<double>();
            // The first read opens connections and warms the server's buffers; it does not count.
            await ReadPartAsync(host, part, inTransaction);
            for (var i = 0; i < repeats; i++) times.Add((await ReadPartAsync(host, part, inTransaction)).Milliseconds);

            times.Sort();
            await ReadPartAsync(counted, part, inTransaction);
            var (_, received) = await ReadPartAsync(counted, part, inTransaction);
            return $"{times[times.Count / 2]:F2} ms | {received / 1024.0:N1} KiB";
        }

        Console.WriteLine();
        Console.WriteLine($"Range reads of a 512 MiB blob, median of {repeats}, with the bytes received from the server");
        Console.WriteLine("| Part | Streaming | Received | In a transaction | Received |");
        Console.WriteLine("|---|---|---|---|---|");
        foreach (var (name, part) in new (string, BlobReadOptions)[] {
                     ("4 KiB from the middle of a row", new() { Offset = 300 * MiB + rowSize / 2, Length = 4096 }),
                     ("64 KiB from the middle of a row", new() { Offset = 300 * MiB + rowSize / 2, Length = 65536 }),
                     ("4 KiB across two rows", new() { Offset = 300 * MiB - 2048, Length = 4096 }),
                     ("1 MiB, one row", new() { Offset = 300 * MiB, Length = MiB }),
                     ("16 MiB from the middle of a row", new() { Offset = 300 * MiB + rowSize / 2, Length = 16 * MiB })
                 })
            Console.WriteLine($"| {name} | {await MeasureAsync(part, false)} | {await MeasureAsync(part, true)} |");

        await CleanAsync(connectionString);
    }

    private static ServiceProvider BuildHost(string connectionString, int rowSize) {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(connectionString);
        services.AddElarionMigrations(options => options.ApplyOnStartup = false);
        services.AddElarionPostgreSqlBlobStore(options => options.ContentRowSize = rowSize);
        services.AddElarionPostgreSqlStagedUploads();
        return services.BuildServiceProvider();
    }

    private static BlobUploadRequest Request(string name) {
        return new BlobUploadRequest { Container = "bench", Name = name, ContentType = "application/octet-stream" };
    }

    private static async Task ReadAsync(IBlobStore store, BlobRef blobRef, TimeSpan hold = default) {
        await using var download = await store.OpenReadAsync(blobRef, CancellationToken.None);
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[256 * 1024];
        int read;
        while ((read = await download!.Content.ReadAsync(buffer)) > 0) sha256.AppendData(buffer, 0, read);

        if (hold > TimeSpan.Zero) await Task.Delay(hold);

        if (Convert.ToHexStringLower(sha256.GetHashAndReset()) != download.Metadata.ContentSha256)
            throw new InvalidOperationException($"Blob {blobRef.Value} read back with another hash.");
    }

    // Deletes what a part stored, vacuums the rows and checkpoints, so the next part starts on a table of the same size and
    // without the checkpoint the last one's WAL would set off.
    private static async Task CleanAsync(string connectionString) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        foreach (var sql in new[] { "DELETE FROM stored_blobs", "DELETE FROM staged_uploads", "VACUUM blob_contents", "CHECKPOINT" }) {
            // The checkpoint writes what the part before left; on a busy disk that outlasts the default 30 s.
            await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 300 };
            await command.ExecuteNonQueryAsync();
        }
    }

    // Runs the operation while sampling every backend of the database every 10 ms; returns the highest resident set of
    // a backend that was not there before.
    private static async Task<long> PeakAsync(string connectionString, Func<Task> operation) {
        var database = new NpgsqlConnectionStringBuilder(connectionString).Database!;
        var before = Backends(database).Keys.ToHashSet();
        var peaks = new Dictionary<int, long>();
        using var stop = new CancellationTokenSource();
        var sampler = Task.Run(async () => {
            while (!stop.IsCancellationRequested) {
                foreach (var (pid, rss) in Backends(database))
                    if (!before.Contains(pid))
                        peaks[pid] = Math.Max(peaks.GetValueOrDefault(pid), rss);

                await Task.Delay(10);
            }
        });
        await operation();
        await stop.CancelAsync();
        await sampler;
        return peaks.Count == 0 ? 0 : peaks.Values.Max();
    }

    private static async Task<long> IdleBackendAsync(string connectionString) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT pg_backend_pid()", connection);
        var pid = (int)(await command.ExecuteScalarAsync())!;
        return Backends(new NpgsqlConnectionStringBuilder(connectionString).Database!).GetValueOrDefault(pid);
    }

    // The client backends of the database, as ps shows them: "postgres: <user> <database> <client> <state>".
    private static Dictionary<int, long> Backends(string database) {
        var start = new ProcessStartInfo("ps", "-axo pid=,rss=,command=") { RedirectStandardOutput = true };
        using var ps = Process.Start(start)!;
        var backends = new Dictionary<int, long>();
        string? line;
        while ((line = ps.StandardOutput.ReadLine()) is not null) {
            var parts = line.Trim().Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3 || !parts[2].StartsWith("postgres: ", StringComparison.Ordinal)) continue;

            var title = parts[2].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (title.Length >= 3 && title[2] == database)
                backends[int.Parse(parts[0], CultureInfo.InvariantCulture)] =
                    long.Parse(parts[1], CultureInfo.InvariantCulture) * 1024;
        }

        ps.WaitForExit();
        return backends;
    }

    private static Task<long> WalAsync(string connectionString) {
        return ScalarAsync<long>(connectionString, "SELECT (pg_current_wal_insert_lsn() - '0/0'::pg_lsn)::bigint");
    }

    private static async Task<T> ScalarAsync<T>(string connectionString, string sql) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private static string Rate(double bytes, TimeSpan elapsed) {
        return (bytes / 1_000_000 / elapsed.TotalSeconds).ToString("F0", CultureInfo.InvariantCulture);
    }

    private static string Option(string[] args, string name, string fallback) {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : fallback;
    }

    /// <summary>A forward-only source of pseudo-random bytes, so a save neither knows its length nor reads a buffer.</summary>
    private sealed class GeneratedStream(long length, int seed) : Stream {
        private ulong _state = 0x9E3779B97F4A7C15UL ^ (ulong)(seed + 1);
        private long _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) {
            return Read(buffer.AsSpan(offset, count));
        }

        public override int Read(Span<byte> buffer) {
            var count = (int)Math.Min(buffer.Length, length - _position);
            var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(buffer[..(count & ~7)]);
            for (var i = 0; i < words.Length; i++) {
                _state ^= _state << 13;
                _state ^= _state >> 7;
                _state ^= _state << 17;
                words[i] = _state;
            }

            for (var i = count & ~7; i < count; i++) buffer[i] = (byte)(_state >> (i % 8 * 8));
            _position += count;
            return count;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) {
            return ValueTask.FromResult(Read(buffer.Span));
        }

        public override void Flush() {
        }

        public override long Seek(long offset, SeekOrigin origin) {
            throw new NotSupportedException();
        }

        public override void SetLength(long value) {
            throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count) {
            throw new NotSupportedException();
        }
    }
}
