using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Elarion.Abstractions.Agents;

namespace Elarion.Agents;

/// <summary>
/// The default agent session store (ADR-0207 decision 6): sessions in a base directory on this node's disk, one folder
/// per session with <c>session.json</c> and the runtime's files under <c>files/</c>; the sessions of a store, where the host keeps
/// several, in a folder of their own under <c>.stores/</c>. Zero setup for one node; an
/// application with more nodes keeps its sessions in PostgreSQL (<c>AddElarionPostgreSqlAgentSessions</c>).
/// </summary>
/// <remarks>
/// Writes to one session are serialized by a lock per session; the runtime writes a session's files from one turn at a
/// time. A path with a <c>..</c> segment, a rooted path, or a backslash is refused, so no session reads outside its
/// folder.
/// </remarks>
public sealed class FileSystemAgentSessionStore : IAgentSessionStore {
    // The runtime reads and writes UTF-8 without a byte-order mark; a length is the file's size in bytes.
    private static readonly UTF8Encoding Utf8 = new(false);

    // No session id has a dot.
    private const string StoresFolder = ".stores";

    private readonly string _root;
    // One per store for good: the locks are the instance's.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, FileSystemAgentSessionStore> _stores = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    /// <summary>Creates the store over a directory, which is created when missing.</summary>
    /// <param name="directory">The base directory.</param>
    public FileSystemAgentSessionStore(string directory) {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        _root = Path.GetFullPath(directory);
        Directory.CreateDirectory(_root);
    }

    /// <inheritdoc />
    public IAgentSessionStore InStore(string key) {
        ArgumentException.ThrowIfNullOrEmpty(key);
        // Hexadecimal, since a key may have what a file name may not, or differ from another in its case only.
        return _stores.GetOrAdd(key, static (key, root) => new FileSystemAgentSessionStore(
            Path.Combine(root, StoresFolder, Convert.ToHexStringLower(Encoding.UTF8.GetBytes(key)))), _root);
    }

    /// <inheritdoc />
    public async ValueTask CreateAsync(AgentSession session, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(session);
        var folder = SessionFolder(session.Id);
        if (Directory.Exists(folder))
            throw new InvalidOperationException($"A session '{session.Id}' exists already.");
        Directory.CreateDirectory(Path.Combine(folder, "files"));
        await WriteRecordAsync(session, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<AgentSession?> FindAsync(string sessionId, CancellationToken ct) {
        var file = Path.Combine(SessionFolder(sessionId), "session.json");
        if (!File.Exists(file))
            return null;
        await using var stream = File.OpenRead(file);
        return await JsonSerializer.DeserializeAsync(stream, AgentStoreJsonContext.Default.AgentSession, ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AgentSession>> ListAsync(string ownerId, CancellationToken ct) {
        var sessions = new List<AgentSession>();
        foreach (var folder in Directory.EnumerateDirectories(_root)) {
            if (Path.GetFileName(folder) == StoresFolder) continue;
            var session = await FindAsync(Path.GetFileName(folder), ct).ConfigureAwait(false);
            if (session is not null && session.OwnerId == ownerId)
                sessions.Add(session);
        }

        return sessions.OrderByDescending(static s => s.CreatedAt).ToArray();
    }

    /// <inheritdoc />
    public async ValueTask SetTitleAsync(string sessionId, string? title, CancellationToken ct) {
        using var _ = await LockAsync(sessionId, ct).ConfigureAwait(false);
        if (await FindAsync(sessionId, ct).ConfigureAwait(false) is { } session)
            await WriteRecordAsync(session with { Title = title }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask SetAccessModeAsync(string sessionId, AgentAccessMode accessMode, CancellationToken ct) {
        using var _ = await LockAsync(sessionId, ct).ConfigureAwait(false);
        if (await FindAsync(sessionId, ct).ConfigureAwait(false) is { } session)
            await WriteRecordAsync(session with { AccessMode = accessMode }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<bool> DeleteAsync(string sessionId, CancellationToken ct) {
        using var _ = await LockAsync(sessionId, ct).ConfigureAwait(false);
        var folder = SessionFolder(sessionId);
        if (!Directory.Exists(folder))
            return false;
        Directory.Delete(folder, true);
        return true;
    }

    /// <inheritdoc />
    public async ValueTask<AgentSessionFile?> GetFileAsync(string sessionId, string path, CancellationToken ct) {
        var full = FilePath(sessionId, path);
        if (Directory.Exists(full))
            return new AgentSessionFile { Path = Normalize(path), IsDirectory = true, ModifiedAt = Directory.GetLastWriteTimeUtc(full) };
        if (!File.Exists(full))
            return null;

        var content = await File.ReadAllTextAsync(full, Utf8, ct).ConfigureAwait(false);
        return new AgentSessionFile {
            Path = Normalize(path), Length = new FileInfo(full).Length, ModifiedAt = File.GetLastWriteTimeUtc(full), Content = content
        };
    }

    /// <inheritdoc />
    public async ValueTask WriteFileAsync(string sessionId, string path, string content, bool append, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(content);
        using var _ = await LockAsync(sessionId, ct).ConfigureAwait(false);
        var full = FilePath(sessionId, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        if (append)
            await File.AppendAllTextAsync(full, content, Utf8, ct).ConfigureAwait(false);
        else
            await File.WriteAllTextAsync(full, content, Utf8, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask CreateDirectoryAsync(string sessionId, string path, CancellationToken ct) {
        Directory.CreateDirectory(FilePath(sessionId, path));
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<AgentSessionFile>> ListFilesAsync(string sessionId, string path, CancellationToken ct) {
        var full = FilePath(sessionId, path);
        if (!Directory.Exists(full))
            return ValueTask.FromResult<IReadOnlyList<AgentSessionFile>>([]);

        var prefix = Normalize(path);
        var entries = new List<AgentSessionFile>();
        foreach (var entry in new DirectoryInfo(full).EnumerateFileSystemInfos().OrderBy(static e => e.Name, StringComparer.Ordinal)) {
            var relative = prefix.Length == 0 ? entry.Name : prefix + "/" + entry.Name;
            entries.Add(entry is FileInfo file
                ? new AgentSessionFile { Path = relative, Length = file.Length, ModifiedAt = file.LastWriteTimeUtc }
                : new AgentSessionFile { Path = relative, IsDirectory = true, ModifiedAt = entry.LastWriteTimeUtc });
        }

        return ValueTask.FromResult<IReadOnlyList<AgentSessionFile>>(entries);
    }

    /// <inheritdoc />
    public async ValueTask RemoveFileAsync(string sessionId, string path, CancellationToken ct) {
        using var _ = await LockAsync(sessionId, ct).ConfigureAwait(false);
        var full = FilePath(sessionId, path);
        if (Directory.Exists(full))
            Directory.Delete(full, true);
        else if (File.Exists(full))
            File.Delete(full);
    }

    /// <inheritdoc />
    public async ValueTask RenameFileAsync(string sessionId, string from, string to, CancellationToken ct) {
        using var _ = await LockAsync(sessionId, ct).ConfigureAwait(false);
        var source = FilePath(sessionId, from);
        var target = FilePath(sessionId, to);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (Directory.Exists(source)) {
            if (Directory.Exists(target))
                Directory.Delete(target, true);
            Directory.Move(source, target);
        }
        else if (File.Exists(source))
            File.Move(source, target, true);
    }

    private async Task WriteRecordAsync(AgentSession session, CancellationToken ct) {
        var file = Path.Combine(SessionFolder(session.Id), "session.json");
        var temporary = file + ".tmp";
        await using (var stream = File.Create(temporary))
            await JsonSerializer.SerializeAsync(stream, session, AgentStoreJsonContext.Default.AgentSession, ct)
                .ConfigureAwait(false);
        File.Move(temporary, file, true);
    }

    private string SessionFolder(string sessionId) {
        if (sessionId.Length == 0 || sessionId.Any(static c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
            throw new ArgumentException($"'{sessionId}' is not a session id.", nameof(sessionId));
        return Path.Combine(_root, sessionId);
    }

    private string FilePath(string sessionId, string path) {
        var normalized = Normalize(path);
        var files = Path.Combine(SessionFolder(sessionId), "files");
        return normalized.Length == 0 ? files : Path.Combine(files, normalized.Replace('/', Path.DirectorySeparatorChar));
    }

    /// <summary>
    /// The session path <paramref name="path"/> names, without leading or trailing <c>/</c>; every store refuses a path
    /// that leaves the session.
    /// </summary>
    /// <exception cref="ArgumentException">The path is absolute, has a <c>\</c>, or an empty, <c>.</c> or <c>..</c>
    /// segment.</exception>
    internal static string Normalize(string path) {
        ArgumentNullException.ThrowIfNull(path);
        var trimmed = path.Trim('/');
        if (trimmed.Contains('\\') || Path.IsPathRooted(trimmed) ||
            trimmed.Split('/').Any(static segment => segment is ".." or "." || segment.Length == 0) && trimmed.Length > 0)
            throw new ArgumentException($"'{path}' is not a relative session path.", nameof(path));
        return trimmed;
    }

    private async Task<IDisposable> LockAsync(string sessionId, CancellationToken ct) {
        var gate = _locks.GetOrAdd(sessionId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        return new Release(gate);
    }

    private sealed class Release(SemaphoreSlim gate) : IDisposable {
        public void Dispose() {
            gate.Release();
        }
    }
}

[JsonSerializable(typeof(AgentSession))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
internal sealed partial class AgentStoreJsonContext : JsonSerializerContext;
