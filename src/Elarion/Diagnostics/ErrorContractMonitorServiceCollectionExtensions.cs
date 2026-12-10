using System.Collections.Concurrent;
using Elarion;
using Elarion.Abstractions;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registration of the development-time error-contract check (ADR-0080).</summary>
public static class ErrorContractMonitorServiceCollectionExtensions {
    /// <summary>
    /// Registers the <see cref="IErrorContractMonitor"/> (idempotent). Whether a handler body returns an
    /// <see cref="AppError"/> code that neither the cases of its result (<see cref="DeclaredErrorAttribute"/>) nor its
    /// <see cref="ProducesErrorAttribute"/> declarations cover is not statically knowable, so the contract is
    /// verified at runtime — only in the Development environment, where each distinct violation is logged once as a
    /// warning. In every other environment the monitor does nothing and costs one failed-result dictionary lookup.
    /// </summary>
    public static IServiceCollection AddElarionErrorContractMonitor(this IServiceCollection services) {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<IErrorContractMonitor>(static sp =>
            sp.GetService<IHostEnvironment>()?.IsDevelopment() == true
                ? new LoggingErrorContractMonitor(sp.GetRequiredService<ILoggerFactory>().CreateLogger("Elarion.ErrorContracts"))
                : NoopErrorContractMonitor.Instance);

        return services;
    }
}
