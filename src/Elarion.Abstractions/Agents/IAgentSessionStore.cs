using Elarion.Abstractions.Hosting;

namespace Elarion.Abstractions.Agents;

/// <summary>
/// Keeps agent sessions (ADR-0207): who owns each session, and the files the agent runtime writes for it (its event log,
/// workspace and checkpoints), so a session resumes on a fresh runtime and, with a shared store, on another node.
/// </summary>
/// <remarks>
/// <para>
/// The store is the authority on ownership: the agents' operations read a session's <see cref="AgentSession.OwnerId"/>
/// before anything else and answer not-found for another user's session. The
/// store itself checks nothing; it is called with ids the caller has already checked.
/// </para>
/// <para>
/// Files are addressed by a relative path with <c>/</c> separators, never a leading <c>/</c> and never a <c>..</c>
/// segment. Directories exist explicitly (<see cref="CreateDirectoryAsync"/>) or implicitly, as the parent of a file.
/// An implementation keeps the content as text; the runtime writes nothing else.
/// </para>
/// </remarks>
[UsesCapability(ElarionCapability.Agents)]
public interface IAgentSessionStore {
    /// <summary>
    /// The sessions of one store where the host keeps several (<see cref="Stores.StoreScope"/>): every member of the answer reads and
    /// writes those only. A host with one database never asks.
    /// </summary>
    /// <param name="key">The store's key, <see cref="AgentSession.Store"/> of its sessions.</param>
    IAgentSessionStore InStore(string key);

    /// <summary>The sessions of the store that <paramref name="session"/> is in.</summary>
    IAgentSessionStore Of(AgentSession session) => session.Store is { } key ? InStore(key) : this;

    /// <summary>Adds a new session.</summary>
    /// <param name="session">The session; its <see cref="AgentSession.Id"/> is new.</param>
    /// <param name="ct">A cancellation token.</param>
    ValueTask CreateAsync(AgentSession session, CancellationToken ct);

    /// <summary>Returns the session, or <see langword="null"/> when there is none with that id.</summary>
    /// <param name="sessionId">The session's id.</param>
    /// <param name="ct">A cancellation token.</param>
    ValueTask<AgentSession?> FindAsync(string sessionId, CancellationToken ct);

    /// <summary>Lists the sessions of one owner, newest first.</summary>
    /// <param name="ownerId">The owner's user id.</param>
    /// <param name="ct">A cancellation token.</param>
    ValueTask<IReadOnlyList<AgentSession>> ListAsync(string ownerId, CancellationToken ct);

    /// <summary>Replaces the session's title.</summary>
    /// <param name="sessionId">The session's id.</param>
    /// <param name="title">The new title, or <see langword="null"/> for none.</param>
    /// <param name="ct">A cancellation token.</param>
    ValueTask SetTitleAsync(string sessionId, string? title, CancellationToken ct);

    /// <summary>Replaces the session's access mode (ADR-0212).</summary>
    /// <param name="sessionId">The session's id.</param>
    /// <param name="accessMode">The new mode.</param>
    /// <param name="ct">A cancellation token.</param>
    ValueTask SetAccessModeAsync(string sessionId, AgentAccessMode accessMode, CancellationToken ct);

    /// <summary>Deletes the session and every file of it; <see langword="false"/> when there was none.</summary>
    /// <param name="sessionId">The session's id.</param>
    /// <param name="ct">A cancellation token.</param>
    ValueTask<bool> DeleteAsync(string sessionId, CancellationToken ct);

    /// <summary>Returns a file with its content, a directory without, or <see langword="null"/> when neither exists.</summary>
    /// <param name="sessionId">The session's id.</param>
    /// <param name="path">The relative path.</param>
    /// <param name="ct">A cancellation token.</param>
    ValueTask<AgentSessionFile?> GetFileAsync(string sessionId, string path, CancellationToken ct);

    /// <summary>Writes a file, replacing its content, or appending to it when <paramref name="append"/> is set.</summary>
    /// <param name="sessionId">The session's id.</param>
    /// <param name="path">The relative path; missing parent directories are implied.</param>
    /// <param name="content">The text.</param>
    /// <param name="append">Whether to append to an existing file instead of replacing it.</param>
    /// <param name="ct">A cancellation token.</param>
    ValueTask WriteFileAsync(string sessionId, string path, string content, bool append, CancellationToken ct);

    /// <summary>Creates a directory; nothing happens when it exists.</summary>
    /// <param name="sessionId">The session's id.</param>
    /// <param name="path">The relative path.</param>
    /// <param name="ct">A cancellation token.</param>
    ValueTask CreateDirectoryAsync(string sessionId, string path, CancellationToken ct);

    /// <summary>Lists the direct children of a directory, without content; empty when it does not exist.</summary>
    /// <param name="sessionId">The session's id.</param>
    /// <param name="path">The directory's relative path; empty for the session's root.</param>
    /// <param name="ct">A cancellation token.</param>
    ValueTask<IReadOnlyList<AgentSessionFile>> ListFilesAsync(string sessionId, string path, CancellationToken ct);

    /// <summary>Removes a file, or a directory with everything under it; nothing happens when it does not exist.</summary>
    /// <param name="sessionId">The session's id.</param>
    /// <param name="path">The relative path.</param>
    /// <param name="ct">A cancellation token.</param>
    ValueTask RemoveFileAsync(string sessionId, string path, CancellationToken ct);

    /// <summary>Moves a file, or a directory with everything under it, replacing what is at the destination.</summary>
    /// <param name="sessionId">The session's id.</param>
    /// <param name="from">The relative path to move.</param>
    /// <param name="to">The relative path to move it to.</param>
    /// <param name="ct">A cancellation token.</param>
    ValueTask RenameFileAsync(string sessionId, string from, string to, CancellationToken ct);
}

/// <summary>An agent session: one conversation of one user with one agent (ADR-0207).</summary>
public sealed record AgentSession {
    /// <summary>The session's id, unguessable.</summary>
    public required string Id { get; init; }

    /// <summary>The user id of the user who opened the session, its only owner.</summary>
    public required string OwnerId { get; init; }

    /// <summary>
    /// The key of the store the session is in, where the host keeps several (<see cref="IAgentSessionStore.InStore"/>);
    /// <see langword="null"/> on one database.
    /// </summary>
    public string? Store { get; init; }

    /// <summary>The name of the agent the session talks to.</summary>
    public required string Agent { get; init; }

    /// <summary>A title for lists, or <see langword="null"/> until one is known.</summary>
    public string? Title { get; init; }

    /// <summary>When the session was opened.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>
    /// How much the agent may do in this session, chosen by its owner (ADR-0212); <see cref="AgentAccessMode.ReadOnly"/>
    /// for a session stored before modes existed.
    /// </summary>
    public AgentAccessMode AccessMode { get; init; } = AgentAccessMode.ReadOnly;
}

/// <summary>
/// How much an agent may do in a session (ADR-0212): a level, each allowing what the one before it allows and more. The
/// user's own permissions bound every level, and a command still asks for approval at every level.
/// </summary>
public enum AgentAccessMode {
    /// <summary>
    /// Only the application's queries, and remote MCP tools that declare themselves read-only or that the agent lists as
    /// safe to read with. The default: the least power.
    /// </summary>
    ReadOnly = 0,

    /// <summary>Queries and commands, each command after the user's approval as the approval policy says.</summary>
    ReadWrite = 1
}

/// <summary>A file or directory of an agent session (ADR-0207).</summary>
public sealed record AgentSessionFile {
    /// <summary>The relative path, with <c>/</c> separators.</summary>
    public required string Path { get; init; }

    /// <summary>Whether this is a directory.</summary>
    public bool IsDirectory { get; init; }

    /// <summary>A file's size in bytes, its content encoded as UTF-8 without a byte-order mark; 0 for a directory.</summary>
    public long Length { get; init; }

    /// <summary>When the file was last written.</summary>
    public required DateTimeOffset ModifiedAt { get; init; }

    /// <summary>The content, when the file was read with it; <see langword="null"/> for a directory and in a listing.</summary>
    public string? Content { get; init; }
}
