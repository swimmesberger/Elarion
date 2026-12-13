using Elarion.Abstractions.Agents;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;

namespace Elarion.Agents.Copilot;

/// <summary>
/// The runtime's session filesystem over the application's <see cref="IAgentSessionStore"/> (ADR-0207): every file
/// the runtime writes for a session (its event log, workspace and checkpoints) is a file of that session in the store,
/// so a fresh runtime, on this node or another one sharing the store, resumes the session from the store alone.
/// </summary>
/// <remarks>
/// The runtime addresses files by absolute POSIX paths under the roots the client names
/// (<see cref="CopilotAgentRuntime.SessionStatePath"/>, <see cref="CopilotAgentRuntime.WorkingDirectory"/>); the store
/// keeps them as relative paths, the leading <c>/</c> left out.
/// </remarks>
internal sealed class AgentSessionFsProvider(IAgentSessionStore store, string sessionId) : SessionFsProvider {
    internal static string ToStorePath(string path) {
        ArgumentNullException.ThrowIfNull(path);
        return path.Replace('\\', '/').Trim('/');
    }

    protected override async Task<string> ReadFileAsync(string path, CancellationToken cancellationToken) {
        var file = await store.GetFileAsync(sessionId, ToStorePath(path), cancellationToken).ConfigureAwait(false);
        return file is { IsDirectory: false, Content: { } content } ? content : throw new FileNotFoundException(path);
    }

    protected override async Task WriteFileAsync(string path, string content, int? mode, CancellationToken cancellationToken) {
        await store.WriteFileAsync(sessionId, ToStorePath(path), content, false, cancellationToken).ConfigureAwait(false);
    }

    protected override async Task AppendFileAsync(string path, string content, int? mode, CancellationToken cancellationToken) {
        await store.WriteFileAsync(sessionId, ToStorePath(path), content, true, cancellationToken).ConfigureAwait(false);
    }

    protected override async Task<bool> ExistsAsync(string path, CancellationToken cancellationToken) {
        var stored = ToStorePath(path);
        return stored.Length == 0 ||
               await store.GetFileAsync(sessionId, stored, cancellationToken).ConfigureAwait(false) is not null;
    }

    protected override async Task<SessionFsStatResult> StatAsync(string path, CancellationToken cancellationToken) {
        var stored = ToStorePath(path);
        if (stored.Length == 0)
            return new SessionFsStatResult { IsDirectory = true, Mtime = DateTimeOffset.UnixEpoch, Birthtime = DateTimeOffset.UnixEpoch };

        var file = await store.GetFileAsync(sessionId, stored, cancellationToken).ConfigureAwait(false)
                   ?? throw new FileNotFoundException(path);
        return new SessionFsStatResult {
            IsFile = !file.IsDirectory, IsDirectory = file.IsDirectory, Size = file.Length, Mtime = file.ModifiedAt,
            Birthtime = file.ModifiedAt
        };
    }

    protected override async Task MakeDirectoryAsync(string path, bool recursive, int? mode, CancellationToken cancellationToken) {
        var stored = ToStorePath(path);
        if (stored.Length > 0)
            await store.CreateDirectoryAsync(sessionId, stored, cancellationToken).ConfigureAwait(false);
    }

    protected override async Task<IList<string>> ReadDirectoryAsync(string path, CancellationToken cancellationToken) {
        var entries = await store.ListFilesAsync(sessionId, ToStorePath(path), cancellationToken).ConfigureAwait(false);
        return [.. entries.Select(static entry => Name(entry.Path))];
    }

    protected override async Task<IList<SessionFsReaddirWithTypesEntry>> ReadDirectoryWithTypesAsync(string path,
        CancellationToken cancellationToken) {
        var entries = await store.ListFilesAsync(sessionId, ToStorePath(path), cancellationToken).ConfigureAwait(false);
        return [
            .. entries.Select(static entry => new SessionFsReaddirWithTypesEntry {
                Name = Name(entry.Path),
                Type = entry.IsDirectory ? SessionFsReaddirWithTypesEntryType.Directory : SessionFsReaddirWithTypesEntryType.File
            })
        ];
    }

    protected override async Task RemoveAsync(string path, bool recursive, bool force, CancellationToken cancellationToken) {
        await store.RemoveFileAsync(sessionId, ToStorePath(path), cancellationToken).ConfigureAwait(false);
    }

    protected override async Task RenameAsync(string src, string dest, CancellationToken cancellationToken) {
        await store.RenameFileAsync(sessionId, ToStorePath(src), ToStorePath(dest), cancellationToken).ConfigureAwait(false);
    }

    private static string Name(string path) {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? path : path[(slash + 1)..];
    }
}
