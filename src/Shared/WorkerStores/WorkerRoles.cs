using Elarion.Abstractions.Coordination;

namespace Elarion.WorkerStores;

/// <summary>
/// The roles this process holds now, from the host's role leases: a message or an entry for a role is
/// handled by the holder alone. A host without role leases holds none, so a message for one waits there.
/// </summary>
internal sealed class WorkerRoles(IRoleLeaseRegistry? registry) {
    /// <summary>The roles held now; read without I/O.</summary>
    public IReadOnlyCollection<string> Held() {
        if (registry is null || registry.Leases.Count == 0) return [];

        return [.. registry.Leases.Where(static lease => lease.IsHeld).Select(static lease => lease.Role)];
    }

    /// <summary>Whether this process may run what is for <paramref name="role"/>: it has none, or its lease is held here.</summary>
    public bool MayRun(string? role) {
        return role is null
               || (registry is not null
                   && registry.Leases.Any(lease => lease.IsHeld && string.Equals(lease.Role, role, StringComparison.Ordinal)));
    }
}
