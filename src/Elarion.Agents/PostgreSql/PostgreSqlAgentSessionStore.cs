using System.Text;
using Elarion.Abstractions.Agents;
using Elarion.Abstractions.Stores;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Agents.PostgreSql;

/// <summary>
/// The durable <see cref="IAgentSessionStore"/>, written once against the SQL session (ADR-0145, ADR-0207): every call
/// runs on a session of its own on the host's <see cref="ISqlDatabase"/>, outside any request's unit of work,
/// because the agent runtime writes a session's state while a turn streams, not as part of a business transaction.
/// </summary>
/// <remarks>
/// A file is a row of <c>elarion_agent_session_files</c>, a directory a row too, so a session's tree is read by its
/// <c>parent</c> column. Moves and removals of a directory touch the rows under its path prefix in one transaction. The
/// rows go with their session: deleting it cascades. Where the host keeps several stores, each has the
/// tables and its own sessions (ADR-0327).
/// </remarks>
internal sealed class PostgreSqlAgentSessionStore(IServiceScopeFactory scopeFactory, TimeProvider time, IStoreLoop? stores = null, string? key = null)
    : IAgentSessionStore {
    /// <inheritdoc />
    public IAgentSessionStore InStore(string key) {
        return stores is null
            ? throw new InvalidOperationException($"The agent sessions of the store '{key}' cannot be read: this host has one database.")
            : new PostgreSqlAgentSessionStore(stores.Store(key), time, stores, key);
    }

    /// <inheritdoc />
    public async ValueTask CreateAsync(AgentSession session, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(session);
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var sql = await Database(scope).OpenSessionAsync(ct).ConfigureAwait(false);
        var inserted = await sql.ExecuteAsync(
                $"""
                 INSERT INTO {AgentSessionRow.Table} (id, owner_id, agent, title, created_at, access_mode)
                 VALUES ({session.Id}, {session.OwnerId}, {session.Agent}, {session.Title},
                         {session.CreatedAt}, {ModeName(session.AccessMode)})
                 ON CONFLICT (id) DO NOTHING
                 """,
                ct)
            .ConfigureAwait(false);
        if (inserted == 0)
            throw new InvalidOperationException($"A session '{session.Id}' exists already.");
    }

    /// <inheritdoc />
    public async ValueTask<AgentSession?> FindAsync(string sessionId, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(sessionId);
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var sql = await Database(scope).OpenSessionAsync(ct).ConfigureAwait(false);
        var row = await sql.QueryFirstOrDefaultAsync<AgentSessionRow>($"{AgentSessionRow.Select} WHERE id = {sessionId}", ct)
            .ConfigureAwait(false);
        return row is null ? null : ToSession(row);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AgentSession>> ListAsync(string ownerId, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(ownerId);
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var sql = await Database(scope).OpenSessionAsync(ct).ConfigureAwait(false);
        var rows = await sql.QueryAsync<AgentSessionRow>(
                $"""
                 {AgentSessionRow.Select}
                 WHERE owner_id = {ownerId}
                 ORDER BY created_at DESC, id
                 """,
                ct)
            .ConfigureAwait(false);
        return rows.Select(ToSession).ToArray();
    }

    /// <inheritdoc />
    public async ValueTask SetTitleAsync(string sessionId, string? title, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(sessionId);
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var sql = await Database(scope).OpenSessionAsync(ct).ConfigureAwait(false);
        await sql.ExecuteAsync($"UPDATE {AgentSessionRow.Table} SET title = {title} WHERE id = {sessionId}", ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask SetAccessModeAsync(string sessionId, AgentAccessMode accessMode, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(sessionId);
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var sql = await Database(scope).OpenSessionAsync(ct).ConfigureAwait(false);
        await sql.ExecuteAsync(
                $"UPDATE {AgentSessionRow.Table} SET access_mode = {ModeName(accessMode)} WHERE id = {sessionId}", ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<bool> DeleteAsync(string sessionId, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(sessionId);
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var sql = await Database(scope).OpenSessionAsync(ct).ConfigureAwait(false);
        return await sql.ExecuteAsync($"DELETE FROM {AgentSessionRow.Table} WHERE id = {sessionId}", ct)
            .ConfigureAwait(false) > 0;
    }

    /// <inheritdoc />
    public async ValueTask<AgentSessionFile?> GetFileAsync(string sessionId, string path, CancellationToken ct) {
        var normalized = FileSystemAgentSessionStore.Normalize(path);
        if (normalized.Length == 0)
            return new AgentSessionFile { Path = "", IsDirectory = true, ModifiedAt = time.GetUtcNow() };
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var sql = await Database(scope).OpenSessionAsync(ct).ConfigureAwait(false);
        var row = await sql.QueryFirstOrDefaultAsync<AgentSessionFileRow>(
                $"{AgentSessionFileRow.Select} WHERE session_id = {sessionId} AND path = {normalized}", ct)
            .ConfigureAwait(false);
        return row is null ? null : ToFile(row, true);
    }

    /// <inheritdoc />
    public async ValueTask WriteFileAsync(string sessionId, string path, string content, bool append, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(content);
        var normalized = FileSystemAgentSessionStore.Normalize(path);
        if (normalized.Length == 0)
            throw new ArgumentException("The session's root is a directory.", nameof(path));
        var now = time.GetUtcNow();
        var length = (long)Encoding.UTF8.GetByteCount(content);
        var parent = Parent(normalized);
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var transaction = await Database(scope).BeginTransactionAsync(cancellationToken: ct)
            .ConfigureAwait(false);
        await AddDirectoriesAsync(transaction, sessionId, parent, now, ct).ConfigureAwait(false);
        if (append)
            await transaction.ExecuteAsync(
                    $"""
                     INSERT INTO {AgentSessionFileRow.Table}
                         (session_id, path, parent, is_directory, content, length, modified_at)
                     VALUES ({sessionId}, {normalized}, {parent}, false, {content}, {length}, {now})
                     ON CONFLICT (session_id, path) DO UPDATE
                     SET content = {AgentSessionFileRow.Table}.content || excluded.content,
                         length = {AgentSessionFileRow.Table}.length + excluded.length,
                         modified_at = excluded.modified_at
                     """,
                    ct)
                .ConfigureAwait(false);
        else
            await transaction.ExecuteAsync(
                    $"""
                     INSERT INTO {AgentSessionFileRow.Table}
                         (session_id, path, parent, is_directory, content, length, modified_at)
                     VALUES ({sessionId}, {normalized}, {parent}, false, {content}, {length}, {now})
                     ON CONFLICT (session_id, path) DO UPDATE
                     SET content = excluded.content, length = excluded.length, modified_at = excluded.modified_at
                     """,
                    ct)
                .ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask CreateDirectoryAsync(string sessionId, string path, CancellationToken ct) {
        var normalized = FileSystemAgentSessionStore.Normalize(path);
        if (normalized.Length == 0)
            return;
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var transaction = await Database(scope).BeginTransactionAsync(cancellationToken: ct)
            .ConfigureAwait(false);
        await AddDirectoriesAsync(transaction, sessionId, normalized, time.GetUtcNow(), ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AgentSessionFile>> ListFilesAsync(string sessionId, string path, CancellationToken ct) {
        var normalized = FileSystemAgentSessionStore.Normalize(path);
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var sql = await Database(scope).OpenSessionAsync(ct).ConfigureAwait(false);
        var rows = await sql.QueryAsync<AgentSessionFileRow>(
                $"""
                 {AgentSessionFileRow.Select}
                 WHERE session_id = {sessionId} AND parent = {normalized}
                 ORDER BY path COLLATE "C"
                 """,
                ct)
            .ConfigureAwait(false);
        return rows.Select(static row => ToFile(row, false)).ToArray();
    }

    /// <inheritdoc />
    public async ValueTask RemoveFileAsync(string sessionId, string path, CancellationToken ct) {
        var normalized = FileSystemAgentSessionStore.Normalize(path);
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var sql = await Database(scope).OpenSessionAsync(ct).ConfigureAwait(false);
        if (normalized.Length == 0)
            await sql.ExecuteAsync($"DELETE FROM {AgentSessionFileRow.Table} WHERE session_id = {sessionId}", ct)
                .ConfigureAwait(false);
        else
            await sql.ExecuteAsync(
                    $"""
                     DELETE FROM {AgentSessionFileRow.Table}
                     WHERE session_id = {sessionId} AND (path = {normalized} OR starts_with(path, {normalized + "/"}))
                     """,
                    ct)
                .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask RenameFileAsync(string sessionId, string from, string to, CancellationToken ct) {
        var source = FileSystemAgentSessionStore.Normalize(from);
        var target = FileSystemAgentSessionStore.Normalize(to);
        if (source.Length == 0 || target.Length == 0)
            throw new ArgumentException("The session's root cannot be moved, nor replaced.");
        if (source == target)
            return;
        if (target.StartsWith(source + "/", StringComparison.Ordinal))
            throw new ArgumentException($"'{from}' cannot be moved into itself.", nameof(to));

        var now = time.GetUtcNow();
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var transaction = await Database(scope).BeginTransactionAsync(cancellationToken: ct)
            .ConfigureAwait(false);
        var exists = await transaction.QueryValueAsync<bool>(
                $"SELECT EXISTS (SELECT 1 FROM {AgentSessionFileRow.Table} WHERE session_id = {sessionId} AND path = {source})",
                ct)
            .ConfigureAwait(false);
        if (!exists)
            return;

        // What is at the destination is replaced, then the source and everything under it take the destination's path.
        await transaction.ExecuteAsync(
                $"""
                 DELETE FROM {AgentSessionFileRow.Table}
                 WHERE session_id = {sessionId} AND (path = {target} OR starts_with(path, {target + "/"}))
                 """,
                ct)
            .ConfigureAwait(false);
        await AddDirectoriesAsync(transaction, sessionId, Parent(target), now, ct).ConfigureAwait(false);
        // substr counts from 1: the source's path ends at its length, its descendants' rest starts with the '/'.
        var cut = source.Length + 1;
        var targetParent = Parent(target);
        await transaction.ExecuteAsync(
                $"""
                 UPDATE {AgentSessionFileRow.Table}
                 SET path = CASE WHEN path = {source} THEN {target} ELSE {target} || substr(path, {cut}) END,
                     parent = CASE WHEN path = {source} THEN {targetParent} ELSE {target} || substr(parent, {cut}) END,
                     modified_at = CASE WHEN path = {source} THEN {now} ELSE modified_at END
                 WHERE session_id = {sessionId} AND (path = {source} OR starts_with(path, {source + "/"}))
                 """,
                ct)
            .ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    // The rows of a directory and of every directory above it, each added only when missing.
    private static async Task AddDirectoriesAsync(ISqlTransaction transaction, string sessionId, string directory,
        DateTimeOffset now, CancellationToken ct) {
        for (var path = directory; path.Length > 0; path = Parent(path)) {
            var parent = Parent(path);
            await transaction.ExecuteAsync(
                    $"""
                     INSERT INTO {AgentSessionFileRow.Table}
                         (session_id, path, parent, is_directory, content, length, modified_at)
                     VALUES ({sessionId}, {path}, {parent}, true, NULL, 0, {now})
                     ON CONFLICT (session_id, path) DO NOTHING
                     """,
                    ct)
                .ConfigureAwait(false);
        }
    }

    private static string Parent(string path) {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? "" : path[..slash];
    }

    private static ISqlDatabase Database(AsyncServiceScope scope) {
        return scope.ServiceProvider.GetRequiredService<ISqlDatabase>();
    }

    private AgentSession ToSession(AgentSessionRow row) {
        return new AgentSession {
            Id = row.Id, OwnerId = row.OwnerId, Store = key, Agent = row.Agent, Title = row.Title,
            CreatedAt = row.CreatedAt,
            // A name this version does not know is the least power, never more.
            AccessMode = row.AccessMode == "readWrite" ? AgentAccessMode.ReadWrite : AgentAccessMode.ReadOnly
        };
    }

    private static string ModeName(AgentAccessMode mode) {
        return mode switch {
            AgentAccessMode.ReadWrite => "readWrite",
            _ => "readOnly"
        };
    }

    private static AgentSessionFile ToFile(AgentSessionFileRow row, bool withContent) {
        return new AgentSessionFile {
            Path = row.Path, IsDirectory = row.IsDirectory, Length = row.Length, ModifiedAt = row.ModifiedAt,
            Content = withContent && !row.IsDirectory ? row.Content : null
        };
    }
}
