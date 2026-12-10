using System.Data;
using Elarion.Pipeline;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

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
