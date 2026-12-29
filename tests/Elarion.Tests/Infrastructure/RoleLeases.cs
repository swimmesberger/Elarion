using Elarion.Abstractions.Coordination;

namespace Elarion.Tests.Infrastructure;

/// <summary>The role leases of one node of a test.</summary>
internal sealed class FakeRoleLeaseRegistry(params IRoleLease[] leases) : IRoleLeaseRegistry {
    public IReadOnlyCollection<IRoleLease> Leases { get; } = leases;
}

/// <summary>A role lease a test takes and loses by hand.</summary>
internal sealed class MutableRoleLease : IRoleLease {
    private volatile Func<bool>? _held;

    public required string Role { get; init; }

    public bool IsHeld {
        get => _held?.Invoke() ?? false;
        set => _held = () => value;
    }

    // Says how it is at the moment it is asked for; it does not fire later.
    public CancellationToken HoldEnded => new(!IsHeld);

    public string? CurrentHolder => null;

    /// <summary>Whether the lease is held is asked at every look.</summary>
    public void HeldWhile(Func<bool> held) {
        _held = held;
    }
}
