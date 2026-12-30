namespace Elarion.Sql.Sqlite;

/// <summary>
/// A backup of everything the application keeps in SQLite, as one tar archive (ADR-0327): the application's file, and with
/// <c>SqliteTenantStores</c> the file of every tenant. <c>AddElarionSqlite</c> registers it; a job writes the archive to where the
/// application keeps its backups. The command <c>backup create</c> writes the same archive to a file, and <c>backup restore</c> puts
/// it back.
/// </summary>
/// <remarks>
/// Each file is copied with SQLite's own backup while the application goes on, so each is consistent in itself. They are copied one
/// after the other, the application's own last, so that every store in the archive is known to its catalog. The archive holds the
/// data unencrypted, as the files do. What is not in SQLite, such as blobs and a key ring in a directory, is not in it.
/// </remarks>
/// <example>
/// <code>
/// [Job("backup.nightly")]
/// [Schedule(Cron = "0 3 * * *")]
/// [NoTransaction]
/// public sealed class BackUp(ISqliteBackup backup) : IHandler&lt;BackUp.Command&gt; {
///     public sealed record Command : ICommand;
///
///     public async ValueTask&lt;Result&gt; HandleAsync(Command command, CancellationToken ct) {
///         await using var file = File.Create($"/backups/{DateTime.UtcNow:yyyy-MM-dd}.tar");
///         await backup.CreateAsync(file, ct);
///         return Result.Success();
///     }
/// }
/// </code>
/// </example>
public interface ISqliteBackup {
    /// <summary>Writes the archive to <paramref name="destination"/>, which may be a stream that cannot seek.</summary>
    /// <param name="destination">Where the archive goes. It stays open.</param>
    /// <param name="cancellationToken">Cancels the backup, which leaves an archive that <c>backup restore</c> refuses.</param>
    /// <returns>What is in the archive.</returns>
    /// <exception cref="InvalidOperationException">The database is not a file, or the file does not exist yet.</exception>
    Task<SqliteBackupContent> CreateAsync(Stream destination, CancellationToken cancellationToken = default);
}

/// <summary>What an archive of <see cref="ISqliteBackup"/> holds. It is the archive's last entry, <c>elarion-backup.json</c>.</summary>
public sealed record SqliteBackupContent {
    /// <summary>The form of the archive.</summary>
    public int Format { get; init; } = 1;

    /// <summary>When the backup began.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>The tenants whose stores are in it, by id; none in an application without tenants.</summary>
    public required IReadOnlyList<string> Stores { get; init; }
}
