namespace Elarion.Abstractions.Connections;

/// <summary>What one call of <see cref="IClientCommands.SendAsync"/> says differently from the declaration and its scope.</summary>
public sealed record ClientCommandOptions {
    /// <summary>Instead of <see cref="ClientCommandAttribute.Expires"/>.</summary>
    public TimeSpan? Expires { get; init; }

    /// <summary>
    /// The tenant the principal is in, for a caller in no tenant or in the system scope; the caller's when it is
    /// <see langword="null"/>. A caller in a tenant cannot name another one.
    /// </summary>
    public string? TenantId { get; init; }
}
