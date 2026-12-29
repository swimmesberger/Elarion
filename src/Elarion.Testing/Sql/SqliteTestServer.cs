using System.Data.Common;

namespace Elarion.Testing.Sql;

/// <summary>
/// SQLite test databases (ADR-0154): a file per parallel test worker, in a folder of its own under the system's
/// temporary folder, deleted with the server. The SQLite counterpart of <c>PostgreSqlTestServer</c>; it needs no
/// container. Connections to the files are not pooled, so a file a host closed holds no handle.
/// </summary>
/// <example>
/// <code>
/// public sealed class AppFixture() : ElarionTestFixture(SqliteTestServer.Default), IAsyncLifetime {
///     // StartHostAsync gives the host database.ConnectionString as its connection string.
/// }
/// </code>
/// </example>
public sealed class SqliteTestServer : TestDatabaseServer {
    private static readonly Lazy<SqliteTestServer> DefaultServer = new(() => {
        var server = new SqliteTestServer();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => server.DisposeAsync().AsTask().GetAwaiter().GetResult();
        return server;
    });

    private readonly string _directory;
    private int _count;

    /// <summary>Creates a server whose files live in <paramref name="directory"/>, or in a new temporary folder.</summary>
    /// <param name="directory">The folder; <see langword="null"/> creates one under <see cref="Path.GetTempPath"/>.</param>
    public SqliteTestServer(string? directory = null) {
        _directory = directory ?? Path.Combine(Path.GetTempPath(), "elarion-tests", Guid.CreateVersion7().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    /// <summary>The server of the test process, deleted when the process exits.</summary>
    public static SqliteTestServer Default => DefaultServer.Value;

    /// <inheritdoc />
    protected override Task<ElarionTestDatabase> CreateDatabaseAsync(CancellationToken cancellationToken) {
        cancellationToken.ThrowIfCancellationRequested();
        var path = Path.Combine(_directory, $"elarion_test_{Interlocked.Increment(ref _count)}.db");
        return Task.FromResult<ElarionTestDatabase>(new SqliteTestDatabase(path));
    }

    /// <inheritdoc />
    protected override ValueTask DropDatabaseAsync(ElarionTestDatabase database) {
        var path = ((SqliteTestDatabase)database).Path;
        foreach (var file in new[] { path, path + "-wal", path + "-shm", path + "-journal" })
            if (File.Exists(file))
                File.Delete(file);

        // The tenants' files of a host with a store per tenant go with their catalog (ADR-0166).
        if (Directory.Exists(database.TenantDirectory)) Directory.Delete(database.TenantDirectory, true);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public override async ValueTask DisposeAsync() {
        await base.DisposeAsync();
        try {
            if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
        }
        catch (IOException) {
            // A file still open on a platform that refuses to delete it stays in the temporary folder.
        }
        catch (UnauthorizedAccessException) {
            // As above.
        }
    }

    private sealed class SqliteTestDatabase : ElarionTestDatabase {
        public SqliteTestDatabase(string path) {
            Path = path;
            // Built without Microsoft.Data.Sqlite: the keywords are its own, and the builder quotes the path.
            ConnectionString = new DbConnectionStringBuilder { ["Data Source"] = path, ["Pooling"] = "False" }.ConnectionString;
            TenantDirectory = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path)!,
                System.IO.Path.GetFileNameWithoutExtension(path) + "_tenants");
        }

        public string Path { get; }

        public override string Name => Path;

        public override string ConnectionString { get; }

        public override string TenantDirectory { get; }

        protected internal override bool IsConnectionTo(DbConnection connection) {
            var source = connection.DataSource;
            if (string.IsNullOrEmpty(source)) return false;

            // An open SQLite connection names its file with the links in its path resolved (macOS's /var is
            // /private/var), so the file and its folder, which is the server's own, are compared and not the whole path.
            // A tenant's file in the tenant folder is this database's too.
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return string.Equals(Tail(source), Tail(Path), comparison)
                   || string.Equals(Tail(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(source))!),
                       Tail(TenantDirectory), comparison);

            // A path's last two parts: a file and its folder, or a folder and the server's.
            static string Tail(string path) {
                var full = System.IO.Path.GetFullPath(path);
                return System.IO.Path.Combine(System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(full)) ?? "",
                    System.IO.Path.GetFileName(full));
            }
        }
    }
}
