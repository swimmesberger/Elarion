using Elarion.Sql;

namespace Elarion.Agents.PostgreSql;

/// <summary>
/// One agent session and its ownership record (ADR-0207), a row of <c>elarion_agent_sessions</c>, the table the
/// package's migration stream creates.
/// </summary>
[SqlRecord("elarion_agent_sessions")]
internal sealed partial record AgentSessionRow {
    /// <summary>The session's id.</summary>
    [SqlKey]
    public required string Id { get; init; }

    /// <summary>The id of the user the session belongs to.</summary>
    public required string OwnerId { get; init; }

    /// <summary>The tenant the session belongs to; <see langword="null"/> in an application without tenants.</summary>
    public string? TenantId { get; init; }

    /// <summary>The name of the agent the session talks to.</summary>
    public required string Agent { get; init; }

    /// <summary>The session's title.</summary>
    public string? Title { get; init; }

    /// <summary>When the session was opened.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>The session's access mode by name, <c>readOnly</c> or <c>readWrite</c> (ADR-0212).</summary>
    public required string AccessMode { get; init; }
}

/// <summary>
/// One file or directory of a session's state, a row of <c>elarion_agent_session_files</c>. A directory is a row of
/// its own, so an empty one exists; writing a file adds the rows of its parent directories.
/// </summary>
[SqlRecord("elarion_agent_session_files")]
internal sealed partial record AgentSessionFileRow {
    /// <summary>The session the file belongs to.</summary>
    [SqlKey]
    public required string SessionId { get; init; }

    /// <summary>The file's path in the session, relative, with <c>/</c> between its segments.</summary>
    [SqlKey]
    public required string Path { get; init; }

    /// <summary>The path of the directory the file is in; empty at the session's root.</summary>
    public required string Parent { get; init; }

    /// <summary>Whether the row is a directory.</summary>
    public bool IsDirectory { get; init; }

    /// <summary>The file's content; <see langword="null"/> for a directory.</summary>
    public string? Content { get; init; }

    /// <summary>The content's size in bytes, encoded as UTF-8.</summary>
    public long Length { get; init; }

    /// <summary>When the file was last written.</summary>
    public required DateTimeOffset ModifiedAt { get; init; }
}
