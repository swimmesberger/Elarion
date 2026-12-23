using Elarion.Abstractions.Coordination;

namespace Elarion.Jobs;

/// <summary>
/// The roles this process holds now (spec 0104), from the host's role leases: a job bound to a role is run by the holder
/// alone. A host without role leases holds none, so a job of a role waits there.
/// </summary>
internal sealed class JobRoles(IRoleLeaseRegistry? registry) {
    /// <summary>The length of the store's column.</summary>
    public const int MaxLength = 200;

    /// <summary>The roles held now; read without I/O.</summary>
    public IReadOnlyCollection<string> Held() {
        if (registry is null || registry.Leases.Count == 0) return [];

        return [.. registry.Leases.Where(static lease => lease.IsHeld).Select(static lease => lease.Role)];
    }

    /// <summary>Whether this process may run a job of <paramref name="role"/>: it has none, or its lease is held here.</summary>
    public bool MayRun(string? role) {
        return role is null
               || (registry is not null
                   && registry.Leases.Any(lease => lease.IsHeld && string.Equals(lease.Role, role, StringComparison.Ordinal)));
    }
}
