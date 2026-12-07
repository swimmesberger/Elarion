using System.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Elarion.Pipeline;

/// <summary>
/// The host's defaults for the unit of work of every command (ADR-0147): the lock timeout, how often a transaction the
/// database aborted runs again, and the delay before it does. A command's <c>[Transaction]</c> overrides the first two.
/// </summary>
/// <remarks>Register it with <see cref="TransactionServiceCollectionExtensions.ConfigureElarionTransactions"/>.</remarks>
public sealed class TransactionOptions {
    /// <summary>The defaults: a lock timeout of five seconds, two repeated runs, a base delay of 20 ms.</summary>
    public static TransactionOptions Default { get; } = new();

    /// <summary>
    /// How long a statement may wait for a lock before it fails as <c>concurrency.locked</c>; five seconds by default.
    /// <see langword="null"/> leaves the database's own setting (on PostgreSQL <c>lock_timeout</c>, no limit unless the
    /// server sets one), and <see cref="TimeSpan.Zero"/> waits without a limit. Applied where the provider has such a
    /// setting (PostgreSQL); others ignore it.
    /// </summary>
    public TimeSpan? LockTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How many times a transaction the database aborted (a serialization failure or a deadlock) runs again before the
    /// command answers <c>concurrency.contended</c>; two by default, so three runs in all. <c>0</c> never runs it again.
    /// </summary>
    public int Retries { get; set; } = 2;

    /// <summary>
    /// The base of the random delay before a repeated run: the n-th repetition waits a random time up to
    /// <c>RetryDelay × 2^(n-1)</c>, so two transactions that aborted each other do not meet again. 20 ms by default.
    /// </summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromMilliseconds(20);
}

/// <summary>What one command declares about its unit of work with <c>[Transaction]</c>, as the generator emits it.</summary>
/// <param name="IsolationLevel">The isolation level, or <see langword="null"/> for the provider's default.</param>
/// <param name="LockTimeout">The lock timeout (<see cref="TimeSpan.Zero"/>: no limit), or <see langword="null"/> for the host's.</param>
/// <param name="Retries">The number of repeated runs, or <see langword="null"/> for the host's.</param>
public readonly record struct TransactionDeclaration(
    IsolationLevel? IsolationLevel = null,
    TimeSpan? LockTimeout = null,
    int? Retries = null);

/// <summary>DI registration for <see cref="TransactionOptions"/>.</summary>
public static class TransactionServiceCollectionExtensions {
    /// <summary>
    /// Sets the host's defaults for the unit of work of every command: the lock timeout and the repeated runs of an
    /// aborted transaction (ADR-0147). Without a call the defaults of <see cref="TransactionOptions"/> apply.
    /// </summary>
    public static IServiceCollection ConfigureElarionTransactions(
        this IServiceCollection services, Action<TransactionOptions> configure) {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        var options = new TransactionOptions();
        configure(options);
        ArgumentOutOfRangeException.ThrowIfNegative(options.Retries, nameof(TransactionOptions.Retries));
        if (options.LockTimeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(TransactionOptions.LockTimeout), "The lock timeout cannot be negative.");

        services.RemoveAll<TransactionOptions>();
        services.AddSingleton(options);
        return services;
    }
}
