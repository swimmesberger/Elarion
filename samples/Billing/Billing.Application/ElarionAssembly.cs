using Elarion.Abstractions;

// Generation is on because the assembly references Elarion (ADR-0152). The pipeline's stages are the framework's; the
// assembly's own decorator (LoggingDecorator) attaches itself with [HandlerDecorator].

// Error-contract default (ADR-0080): lookups across the modules report a missing client, invoice or send job
// with the kind-default not_found code, so it is declared once for every operation in this assembly instead of
// on each handler. The schema and the generated client list it per method; an operation that never returns it
// only carries a variant its callers never see.
[assembly: ProducesError(ErrorKind.NotFound)]
