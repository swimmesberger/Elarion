namespace Elarion.Abstractions.Hosting;

/// <summary>
/// Asks the host's database for an answer (ADR-0272): the one question behind the host's health and its wait at the start.
/// The SQL session tier registers it for the database the host names, on a store per tenant for the catalog.
/// </summary>
public interface IDatabaseProbe {
    /// <summary>Asks the database once.</summary>
    /// <param name="timeout">
    /// How long the caller waits at most. It holds also when the database accepts the connection and then says nothing.
    /// </param>
    /// <param name="cancellationToken">Cancels the question.</param>
    /// <returns>Whether the database answered, and if not, why and whether that may pass.</returns>
    Task<DatabaseProbeResult> ProbeAsync(TimeSpan timeout, CancellationToken cancellationToken);

    /// <summary>
    /// Asks the database once before the host's migrations ran, as the wait at the start does. A database that lacks only
    /// what the migrations create has answered. The same question as <see cref="ProbeAsync"/> unless the application's own
    /// connections need something the migrations create, such as the role of a host that runs as one module.
    /// </summary>
    /// <param name="timeout">As for <see cref="ProbeAsync"/>.</param>
    /// <param name="cancellationToken">Cancels the question.</param>
    /// <returns>As for <see cref="ProbeAsync"/>.</returns>
    Task<DatabaseProbeResult> ProbeBeforeMigrationsAsync(TimeSpan timeout, CancellationToken cancellationToken) {
        return ProbeAsync(timeout, cancellationToken);
    }
}

/// <summary>What <see cref="IDatabaseProbe"/> found.</summary>
public sealed record DatabaseProbeResult {
    /// <summary>The database answered.</summary>
    public static DatabaseProbeResult Answered { get; } = new() { HasAnswered = true };

    /// <summary>Whether the database answered.</summary>
    public required bool HasAnswered { get; init; }

    /// <summary>
    /// Whether the failure may pass without anybody changing something: a refused connection or a database that is starting
    /// up may, a wrong password does not.
    /// </summary>
    public bool MayPass { get; init; }

    /// <summary>Why the database did not answer, for the log; it holds no credentials.</summary>
    public string? Reason { get; init; }

    /// <summary>The provider's exception, when there is one.</summary>
    public Exception? Exception { get; init; }
}
