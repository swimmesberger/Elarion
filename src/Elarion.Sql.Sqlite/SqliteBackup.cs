using System.Formats.Tar;
using System.Text.Json;
using System.Text.Json.Serialization;
using Elarion.Sql.Tenancy;
using Microsoft.Data.Sqlite;

namespace Elarion.Sql.Sqlite;

/// <summary>
/// The archive of the application's file and its tenants' files (ADR-0327): <c>stores/{tenant}.db</c> for each,
/// <c>application.db</c>, and the list of what belongs together as the last entry, so an archive that was cut off has none.
/// </summary>
/// <param name="connectionString">The application's database.</param>
/// <param name="storesDirectory">Where the tenants' files are; <see langword="null"/> in an application without tenants.</param>
/// <param name="time">The clock.</param>
internal sealed class SqliteBackup(string connectionString, Func<string>? storesDirectory = null, TimeProvider? time = null) : ISqliteBackup {
    private const string ApplicationEntry = "application.db";
    private const string ContentEntry = "elarion-backup.json";
    private const string StoreFolder = "stores/";
    private const string Extension = ".db";
    private static readonly string[] Companions = ["-wal", "-shm", "-journal"];

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public async Task<SqliteBackupContent> CreateAsync(Stream destination, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(destination);
        var createdAt = _time.GetUtcNow();
        var application = ApplicationFile();
        if (!File.Exists(application))
            throw new InvalidOperationException($"There is nothing to back up: {application} does not exist.");

        // Only the person the application runs as can read it. One copy is in it at a time, besides the application's.
        var copies = Directory.CreateTempSubdirectory("elarion-backup-");
        try {
            await using var archive = new TarWriter(destination, TarEntryFormat.Pax, leaveOpen: true);
            var packed = new HashSet<string>(StringComparer.Ordinal);
            var copy = Path.Combine(copies.FullName, "store" + Extension);
            var catalog = Path.Combine(copies.FullName, ApplicationEntry);
            var stores = ListStores();
            while (true) {
                foreach (var store in stores.Where(store => !packed.Contains(store))) {
                    cancellationToken.ThrowIfCancellationRequested();
                    try {
                        Copy(StoreFile(store), copy);
                    }
                    catch (SqliteException) when (!File.Exists(StoreFile(store))) {
                        continue; // erased since it was listed
                    }

                    await PackAsync(archive, StoreFolder + store + Extension, copy, createdAt, cancellationToken).ConfigureAwait(false);
                    File.Delete(copy);
                    packed.Add(store);
                }

                File.Delete(catalog);
                Copy(application, catalog);
                // A tenant made or erased meanwhile may be in this copy of the catalog without its file, or the other way round.
                var now = ListStores();
                if (now.SequenceEqual(stores, StringComparer.Ordinal)) break;

                stores = now;
            }

            await PackAsync(archive, ApplicationEntry, catalog, createdAt, cancellationToken).ConfigureAwait(false);
            var content = new SqliteBackupContent { CreatedAt = createdAt, Stores = stores };
            using var list = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(content, SqliteBackupJsonContext.Default.SqliteBackupContent));
            await WriteAsync(archive, ContentEntry, list, createdAt, cancellationToken).ConfigureAwait(false);
            return content;
        }
        finally {
            copies.Delete(recursive: true);
        }
    }

    /// <summary>
    /// Puts the files of <paramref name="archive"/> in place, all of them or that of <paramref name="store"/>, after each was
    /// checked. The files they replace are kept, in a folder beside them.
    /// </summary>
    /// <returns>What was in the archive, and the folders with the files that were replaced.</returns>
    /// <exception cref="InvalidOperationException">The archive is not whole, does not hold the store, or a file is in use.</exception>
    public async Task<(SqliteBackupContent Content, IReadOnlyList<string> Kept)> RestoreAsync(Stream archive, string? store,
        CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(archive);
        var application = ApplicationFile();
        // Staged where the files go, so that putting them in place is a rename.
        var applicationFolder = Path.GetDirectoryName(application)!;
        var suffix = Guid.NewGuid().ToString("N");
        var applicationStage = Path.Combine(applicationFolder, ".elarion-restore-" + suffix);
        var storeStage = storesDirectory is null ? null : Path.Combine(StoresDirectory(), ".elarion-restore-" + suffix);
        try {
            var (content, staged) = await UnpackAsync(archive, store, applicationStage, storeStage, cancellationToken).ConfigureAwait(false);
            foreach (var (_, file) in staged) Check(file);

            var targets = staged.Select(entry => (entry.Staged, Target: entry.Store is null ? application : StoreFile(entry.Store))).ToList();
            // Of a whole restore the stores go too that the archive does not have: its catalog does not know them.
            var replaced = store is null
                ? [application, .. storesDirectory is null ? [] : ListStores().Select(StoreFile)]
                : targets.ConvertAll(static entry => entry.Target);
            foreach (var file in replaced.Where(File.Exists)) ThrowIfInUse(file);

            var kept = KeepReplaced(replaced);
            foreach (var (from, to) in targets) File.Move(from, to);
            return (content, kept);
        }
        finally {
            foreach (var stage in new[] { applicationStage, storeStage })
                if (Directory.Exists(stage))
                    Directory.Delete(stage, recursive: true);
        }
    }

    private static async Task<(SqliteBackupContent Content, List<(string? Store, string Staged)> Files)> UnpackAsync(Stream archive,
        string? wanted, string applicationStage, string? storeStage, CancellationToken cancellationToken) {
        SqliteBackupContent? content = null;
        string? application = null;
        var stores = new Dictionary<string, string>(StringComparer.Ordinal);
        try {
            await using var reader = new TarReader(archive, leaveOpen: true);
            while (await reader.GetNextEntryAsync(cancellationToken: cancellationToken).ConfigureAwait(false) is { } entry) {
                if (entry.Name == ContentEntry && entry.DataStream is { } list) {
                    content = await JsonSerializer.DeserializeAsync(list, SqliteBackupJsonContext.Default.SqliteBackupContent, cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }

                // The names decide where a file goes, so nothing but the two known forms is taken.
                var store = StoreOf(entry.Name);
                if (entry.EntryType != TarEntryType.RegularFile || (store is null && entry.Name != ApplicationEntry))
                    throw new InvalidOperationException($"The archive is no backup of an Elarion application: it holds '{entry.Name}'.");
                if (store is not null && storeStage is null)
                    throw new InvalidOperationException("The archive holds the stores of tenants, and this application has none.");
                if (wanted is not null && store != wanted) continue;

                var folder = store is null ? applicationStage : storeStage!;
                Directory.CreateDirectory(folder);
                var file = Path.Combine(folder, (store ?? "application") + Extension);
                await entry.ExtractToFileAsync(file, overwrite: true, cancellationToken).ConfigureAwait(false);
                if (store is null) application = file;
                else stores[store] = file;
            }
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or JsonException) {
            throw new InvalidOperationException("The archive is damaged or was cut off.", ex);
        }

        if (content is null) throw new InvalidOperationException("The archive is no backup of an Elarion application, or it was cut off.");
        if (content.Format != 1)
            throw new InvalidOperationException($"The archive has form {content.Format}, which this version of Elarion does not know.");
        if (wanted is not null)
            return content.Stores.Contains(wanted) && stores.TryGetValue(wanted, out var one)
                ? (content, [(wanted, one)])
                : throw new InvalidOperationException($"The archive holds no store '{wanted}'.");

        if (application is null || content.Stores.FirstOrDefault(store => !stores.ContainsKey(store)) is not null)
            throw new InvalidOperationException("The archive is damaged: a file of its list is missing.");

        // The application's file last, so that a restore that stops half way leaves no catalog that names a missing store.
        return (content, [.. content.Stores.Select(store => ((string?)store, stores[store])), (null, application)]);
    }

    private List<string> KeepReplaced(IEnumerable<string> files) {
        var name = "before-restore-" + _time.GetUtcNow().ToString("yyyyMMdd-HHmmssfff", System.Globalization.CultureInfo.InvariantCulture);
        var folders = new List<string>();
        foreach (var file in files) {
            foreach (var part in Companions.Select(companion => file + companion).Prepend(file).Where(File.Exists)) {
                var folder = Path.Combine(Path.GetDirectoryName(file)!, name);
                if (!folders.Contains(folder)) {
                    Directory.CreateDirectory(folder);
                    folders.Add(folder);
                }

                File.Move(part, Path.Combine(folder, Path.GetFileName(part)));
            }
        }

        return folders;
    }

    // SQLite's own backup in one step: the copy is the file as one read transaction sees it, its journal mode included.
    private void Copy(string from, string to) {
        using var source = Open(from, SqliteOpenMode.ReadWrite);
        using (var wait = source.CreateCommand()) {
            wait.CommandText = "PRAGMA busy_timeout = 30000";
            wait.ExecuteNonQuery();
        }

        using var target = Open(to, SqliteOpenMode.ReadWriteCreate);
        source.BackupDatabase(target);
    }

    private void Check(string file) {
        try {
            using var connection = Open(file, SqliteOpenMode.ReadWrite);
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA quick_check(1)";
            if (command.ExecuteScalar() as string is { } answer && answer != "ok")
                throw new InvalidOperationException($"The archive is damaged: {Path.GetFileName(file)}: {answer}");
        }
        catch (SqliteException ex) {
            throw new InvalidOperationException($"The archive is damaged: {Path.GetFileName(file)}: {ex.Message}", ex);
        }
    }

    // A file leaves write-ahead mode only when nobody else has it open, so a running application is seen even when it is idle. In
    // the other modes only one that reads or writes right now is.
    private void ThrowIfInUse(string file) {
        try {
            using var connection = Open(file, SqliteOpenMode.ReadWrite);
            using var command = connection.CreateCommand();
            command.CommandTimeout = 1;
            command.CommandText = "PRAGMA journal_mode";
            var isWriteAhead = command.ExecuteScalar() is "wal";
            command.CommandText = isWriteAhead ? "PRAGMA journal_mode = DELETE" : "BEGIN EXCLUSIVE; COMMIT";
            command.ExecuteNonQuery();
            if (!isWriteAhead) return;

            command.CommandText = "PRAGMA journal_mode = WAL";
            command.ExecuteNonQuery();
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6) {
            throw new InvalidOperationException($"{file} is in use. Stop the application before you restore.", ex);
        }
        catch (SqliteException) {
            // A damaged file is a reason to restore. It is kept as it is.
        }
    }

    private SqliteConnection Open(string file, SqliteOpenMode mode) {
        // The application's settings (a password) with this file, and no connection left behind on it.
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder(connectionString) {
            DataSource = file, Mode = mode, Cache = SqliteCacheMode.Default, Pooling = false
        }.ConnectionString);
        try {
            connection.Open();
            return connection;
        }
        catch {
            connection.Dispose();
            throw;
        }
    }

    private static async Task PackAsync(TarWriter archive, string name, string file, DateTimeOffset at, CancellationToken cancellationToken) {
        await using var data = File.OpenRead(file);
        await WriteAsync(archive, name, data, at, cancellationToken).ConfigureAwait(false);
    }

    private static Task WriteAsync(TarWriter archive, string name, Stream data, DateTimeOffset at, CancellationToken cancellationToken) {
        return archive.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, name) {
            DataStream = data, ModificationTime = at, Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        }, cancellationToken);
    }

    private static string? StoreOf(string entry) {
        if (!entry.StartsWith(StoreFolder, StringComparison.Ordinal) || !entry.EndsWith(Extension, StringComparison.Ordinal)) return null;

        var store = entry[StoreFolder.Length..^Extension.Length];
        return TenantIds.IsValid(store) ? store : null;
    }

    private string StoresDirectory() {
        return Path.GetFullPath(storesDirectory!());
    }

    private string StoreFile(string store) {
        return Path.Combine(StoresDirectory(), store + Extension);
    }

    private List<string> ListStores() {
        if (storesDirectory is null || StoresDirectory() is not { } directory || !Directory.Exists(directory)) return [];

        // The application's file may be in the same directory.
        var application = ApplicationFile();
        return Directory.EnumerateFiles(directory, "*" + Extension)
            .Where(file => !string.Equals(file, application, StringComparison.Ordinal))
            .Select(file => Path.GetFileNameWithoutExtension(file)).Where(TenantIds.IsValid).Order(StringComparer.Ordinal).ToList();
    }

    private string ApplicationFile() {
        var settings = new SqliteConnectionStringBuilder(connectionString);
        if (settings.Mode == SqliteOpenMode.Memory || settings.DataSource is "" or ":memory:"
                                                   || settings.DataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Only a database that the connection string names by its path is backed up or restored.");

        // As Microsoft.Data.Sqlite resolves a relative path.
        return Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.GetData("DataDirectory") as string ?? string.Empty, settings.DataSource));
    }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true)]
[JsonSerializable(typeof(SqliteBackupContent))]
internal sealed partial class SqliteBackupJsonContext : JsonSerializerContext;
