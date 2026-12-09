using System.Collections.Concurrent;
using Elarion.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Elarion;

internal sealed class NoopErrorContractMonitor : IErrorContractMonitor {
    public static readonly NoopErrorContractMonitor Instance = new();

    public void Violation(string operation, AppError error, ErrorContract? declared) {
    }
}

internal sealed class LoggingErrorContractMonitor(ILogger logger) : IErrorContractMonitor {
    private readonly ConcurrentDictionary<(string Operation, string Code, ErrorKind Kind), byte> _reported = new();

    public void Violation(string operation, AppError error, ErrorContract? declared) {
        if (!_reported.TryAdd((operation, error.Code, error.Kind), 0)) return;

        if (declared is null)
            logger.LogWarning(
                "Operation {Operation} failed with error code {Code} ({Kind}) that it does not declare. " +
                "Declare it as a case of the handler's result (a [DeclaredError] type), with [ProducesError] on the " +
                "handler when it forwards the error from a service, or on the decorator that returns it, so the " +
                "schema and generated clients describe it.",
                operation, error.Code, error.Kind);
        else
            logger.LogWarning(
                "Operation {Operation} failed with error code {Code} as {Kind} but declares it as {DeclaredKind}.",
                operation, error.Code, error.Kind, declared.Kind);
    }
}
